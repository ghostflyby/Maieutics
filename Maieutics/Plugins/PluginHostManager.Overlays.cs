using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    private readonly Lock _overlayGate = new();
    private readonly Dictionary<string, PluginHostManager> _overlayHosts = new(WorkspacePaths.PathComparer);
    private readonly ConcurrentDictionary<string, PluginHostManager> _hostsByHostId = new(StringComparer.Ordinal);
    private readonly List<Task> _retiringOverlays = [];
    private bool _overlaysStopped;

    private readonly string? _overlayWorkspaceRoot;
    private readonly string? _overlayWorkspacePluginsRoot;
    private readonly string? _workspacePluginDataRoot;
    private readonly string _pluginsRoot;
    private readonly string? _pluginApprovalsPath;
    private readonly bool _includeBuiltInPlugins;
    private readonly IWindowsPipeBootstrap? _windowsPipeBootstrap;
    private readonly ChannelWriter<PluginCapabilityInvocation> _capabilityWriter;
    private readonly Func<string?, bool>? _parentEnablementCheck;
    private readonly Action<IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)>>? _parentApprovalChanged;

    /// <summary>Canonical workspace root when this manager instance owns a dedicated
    /// per-workspace overlaid plugin host, or null for the shared global host.</summary>
    internal string? OverlayWorkspaceRoot => _overlayWorkspaceRoot;

    /// <summary>Returns the number of currently active per-workspace overlay hosts (diagnostics/tests).</summary>
    internal int ActiveOverlayHostCount
    {
        get
        {
            lock (_overlayGate)
            {
                return _overlayHosts.Count;
            }
        }
    }

    /// <summary>Resolves the <see cref="PluginHostManager" /> serving <paramref name="workspaceRoot" />:
    /// returns the shared global host when <paramref name="workspaceRoot" /> is null or has no
    /// workspace-local plugins, or lazily materializes and returns that workspace's dedicated
    /// overlay host (running <c>Overlay(BuiltIn, User, Workspace)</c> as one unified dependency
    /// graph).</summary>
    internal PluginHostManager ResolveHostForWorkspace(string? workspaceRoot)
    {
        if (_overlayWorkspaceRoot is not null ||
            _workspaceRegistry is null ||
            string.IsNullOrWhiteSpace(workspaceRoot))
            return this;

        string normalized;
        try
        {
            normalized = WorkspacePaths.Normalize(workspaceRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return this;
        }

        var pluginsRoot = _workspaceRegistry.GetPluginsRootPath(normalized);
        if (!PluginDiscovery.HasWorkspacePlugins(pluginsRoot))
        {
            RetireOverlayIfPresent(normalized);
            return this;
        }

        return GetOrCreateOverlayHost(normalized, pluginsRoot);
    }

    /// <summary>Ensures the plugin host serving <paramref name="workspaceRoot" /> (global host or
    /// dedicated workspace overlay host) has completed startup discovery.</summary>
    internal async Task<PluginHostManager> EnsureWorkspaceHostReadyAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var target = ResolveHostForWorkspace(workspaceRoot);
        if (!ReferenceEquals(target, this))
        {
            await target.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            bool started;
            lock (_lifecycleGate) started = _starting is not null;
            if (started)
                await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        }

        return target;
    }

    private PluginHostManager GetOrCreateOverlayHost(string normalizedWorkspaceRoot, string workspacePluginsRoot)
    {
        PluginHostManager? created;
        lock (_overlayGate)
        {
            if (_overlaysStopped || _externallyStopped) return this;
            if (_overlayHosts.TryGetValue(normalizedWorkspaceRoot, out var existing))
                return existing;

            created = new PluginHostManager(
                _pluginsRoot,
                _pluginDataRoot,
                _socketPath,
                _denoOptions,
                _modules,
                _sessionRegistry,
                _logger,
                _loggerFactory,
                _timeProvider,
                new FixedMcpWorkspaceRootsSource(normalizedWorkspaceRoot),
                _elicitationPresenter,
                _broker,
                _pluginApprovalsPath,
                _skillCatalog,
                _manifestVariables,
                _includeBuiltInPlugins,
                _windowsPipeBootstrap,
                _runtimeConfiguration,
                _reservedToolNames,
                _settingsResolver,
                _pluginEnabledResolver,
                _sessionWorkspaceRootResolver,
                workspaceRegistry: null,
                overlayWorkspaceRoot: normalizedWorkspaceRoot,
                overlayWorkspacePluginsRoot: workspacePluginsRoot,
                workspaceApprovalsPath: _workspaceRegistry?.GetPluginApprovalsPath(normalizedWorkspaceRoot),
                workspacePluginDataRoot: _workspaceRegistry?.GetPluginDataRoot(normalizedWorkspaceRoot),
                capabilityWriter: _capabilityQueue.Writer,
                parentEnablementCheck: IsContributionsEnabledCore,
                parentApprovalChanged: ForwardOverlayApprovalSnapshot);

            _overlayHosts[normalizedWorkspaceRoot] = created;
            _hostsByHostId[created.HostId] = created;
        }

        _ = StartOverlayHostAsync(created, normalizedWorkspaceRoot);
        return created;
    }

    private async Task StartOverlayHostAsync(PluginHostManager child, string workspaceRoot)
    {
        try
        {
            await child.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Workspace plugin overlay host for '{WorkspaceRoot}' failed to start.",
                workspaceRoot);
        }
    }

    private void ForwardOverlayApprovalSnapshot(
        IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)> snapshot)
    {
        ApprovalSnapshotChanged?.Invoke(snapshot);
    }

    private void StartKnownWorkspaceOverlays()
    {
        if (_overlayWorkspaceRoot is not null || _workspaceRegistry is null) return;
        foreach (var root in _workspaceRegistry.ListKnownRoots())
        {
            var pluginsRoot = _workspaceRegistry.GetPluginsRootPath(root);
            if (PluginDiscovery.HasWorkspacePlugins(pluginsRoot))
                _ = GetOrCreateOverlayHost(root, pluginsRoot);
        }
    }

    private void ReconcileWorkspaceOverlays()
    {
        if (_overlayWorkspaceRoot is not null || _workspaceRegistry is null) return;

        var knownRoots = _workspaceRegistry.ListKnownRoots();
        var activeRoots = new HashSet<string>(knownRoots, WorkspacePaths.PathComparer);
        List<PluginHostManager>? stale = null;
        lock (_overlayGate)
        {
            foreach (var (root, overlay) in _overlayHosts.ToArray())
            {
                var pluginsRoot = _workspaceRegistry.GetPluginsRootPath(root);
                if (activeRoots.Contains(root) && PluginDiscovery.HasWorkspacePlugins(pluginsRoot))
                    continue;

                _overlayHosts.Remove(root);
                _hostsByHostId.TryRemove(overlay.HostId, out _);
                (stale ??= []).Add(overlay);
            }
        }

        if (stale is not null)
        {
            foreach (var overlay in stale)
                TrackRetiringOverlay(overlay);
        }

        foreach (var root in knownRoots)
        {
            var pluginsRoot = _workspaceRegistry.GetPluginsRootPath(root);
            if (PluginDiscovery.HasWorkspacePlugins(pluginsRoot))
                _ = GetOrCreateOverlayHost(root, pluginsRoot);
        }
    }

    private void RetireOverlayIfPresent(string normalizedWorkspaceRoot)
    {
        PluginHostManager? removed = null;
        lock (_overlayGate)
        {
            if (_overlayHosts.Remove(normalizedWorkspaceRoot, out removed))
                _hostsByHostId.TryRemove(removed.HostId, out _);
        }

        if (removed is not null)
            TrackRetiringOverlay(removed);
    }

    private void TrackRetiringOverlay(PluginHostManager overlay)
    {
        var task = DisposeOverlaySafelyAsync(overlay);
        lock (_overlayGate)
        {
            _retiringOverlays.RemoveAll(static item => item.IsCompleted);
            _retiringOverlays.Add(task);
        }
    }

    private async Task DisposeOverlaySafelyAsync(PluginHostManager overlay)
    {
        try
        {
            await overlay.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Disposing retired workspace plugin overlay host for '{WorkspaceRoot}' failed.",
                overlay._overlayWorkspaceRoot);
        }
    }

    private async Task StopAllOverlayHostsAsync(CancellationToken shutdownBudget)
    {
        if (_overlayWorkspaceRoot is not null) return;

        PluginHostManager[] overlays;
        Task[] retiring;
        lock (_overlayGate)
        {
            _overlaysStopped = true;
            overlays = [.. _overlayHosts.Values];
            _overlayHosts.Clear();
            _hostsByHostId.Clear();
            retiring = [.. _retiringOverlays];
            _retiringOverlays.Clear();
        }

        if (overlays.Length == 0 && retiring.Length == 0) return;

        var tasks = new List<Task>(overlays.Length + retiring.Length);
        foreach (var overlay in overlays)
            tasks.Add(DisposeOverlaySafelyAsync(overlay));
        tasks.AddRange(retiring);

        try
        {
            await Task.WhenAll(tasks).WaitAsync(shutdownBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownBudget.IsCancellationRequested)
        {
            _logger.LogWarning("Workspace plugin overlay hosts exceeded the shutdown budget.");
        }
    }

    private PluginHostManager[] SnapshotOverlayHosts()
    {
        if (_overlayWorkspaceRoot is not null) return [];
        lock (_overlayGate)
        {
            return [.. _overlayHosts.Values];
        }
    }

    /// <summary>Routes an incoming control-bus host WebSocket by its PID-verified
    /// <paramref name="hostId" /> to either the global host or a child workspace overlay host.</summary>
    public async Task AttachHostAsync(WebSocket socket, string hostId, CancellationToken cancellationToken)
    {
        if (string.Equals(hostId, HostId, StringComparison.Ordinal))
        {
            await AttachHostAsync(socket, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_hostsByHostId.TryGetValue(hostId, out var overlay))
        {
            await overlay.AttachHostAsync(socket, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await socket.CloseOutputAsync(
                WebSocketCloseStatus.PolicyViolation,
                "unknown plugin host id",
                cancellationToken).ConfigureAwait(false);
        }
    }
}
