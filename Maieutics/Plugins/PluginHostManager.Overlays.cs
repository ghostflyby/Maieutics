using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

/// <summary>Configuration binding a child <see cref="PluginHostManager" /> to one workspace's
/// full overlaid plugin graph (<c>Overlay(BuiltIn, User, Workspace)</c>). Each overlay host
/// runs its own Deno process with workspace-isolated storage for every plugin in the graph
/// (including inherited BuiltIn/User plugins) and suppresses inherited global triggers so
/// background triggers fire only once on the global host.</summary>
internal sealed record PluginHostOverlayConfig(
    string WorkspaceRoot,
    string WorkspacePluginsRoot,
    string? WorkspacePluginDataRoot,
    ChannelWriter<PluginCapabilityInvocation> CapabilityWriter,
    Func<string?, bool> ParentEnablementCheck,
    Action<string?, IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)>> ParentApprovalChanged,
    Action OnEpochChanged,
    Action<string, PluginHostManager> OnWorkspacePluginsEmptied,
    long ParentGlobalGeneration = 0);

internal sealed partial class PluginHostManager
{
    private readonly record struct WorkspaceProbeCacheEntry(
        long GlobalPluginSetGeneration,
        long ParentDirWriteTicks,
        string? FullStamp,
        bool HasPlugins);

    private readonly Lock _overlayGate = new();
    private readonly Dictionary<string, PluginHostManager> _overlayHosts = new(WorkspacePaths.PathComparer);
    private readonly Dictionary<string, WorkspaceProbeCacheEntry> _workspaceProbeCache = new(WorkspacePaths.PathComparer);
    private readonly ConcurrentDictionary<string, PluginHostManager> _hostsByHostId = new(StringComparer.Ordinal);
    private readonly List<Task> _retiringOverlays = [];
    private readonly List<string> _overlaysToRestore = [];
    private long _globalPluginSetGeneration;
    private bool _overlaysStopped;

    private readonly string? _overlayWorkspaceRoot;
    private readonly string? _overlayWorkspacePluginsRoot;
    private readonly string? _workspacePluginDataRoot;
    private readonly long _overlayGlobalGeneration;
    private readonly string _pluginsRoot;
    private readonly string? _pluginApprovalsPath;
    private readonly bool _includeBuiltInPlugins;
    private readonly IWindowsPipeBootstrap? _windowsPipeBootstrap;
    private readonly ChannelWriter<PluginCapabilityInvocation> _capabilityWriter;
    private readonly Func<string?, bool>? _parentEnablementCheck;
    private readonly Action<string?, IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)>>? _parentApprovalChanged;
    private readonly Action? _parentEpochChanged;
    private readonly Action<string, PluginHostManager>? _onWorkspacePluginsEmptied;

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

    /// <summary>Pure O(1) lookup returning the already-ready overlay host for
    /// <paramref name="workspaceRoot" />, or <c>this</c> when none is active and ready.
    /// Performs no filesystem I/O and triggers no lifecycle mutations.</summary>
    internal PluginHostManager TryGetActiveOverlay(string? workspaceRoot)
    {
        if (_overlayWorkspaceRoot is not null || string.IsNullOrWhiteSpace(workspaceRoot))
            return this;

        if (!TryNormalizeWorkspaceRoot(workspaceRoot, out var normalized))
            return this;

        lock (_overlayGate)
        {
            return _overlayHosts.TryGetValue(normalized, out var existing) && existing.IsReady
                ? existing
                : this;
        }
    }

    /// <summary>Lazily materializes or retires the overlay host for <paramref name="workspaceRoot" />
    /// and awaits startup readiness on whichever host serves that workspace. Active overlays
    /// resolve in O(1); absent plugins directories short-circuit via parent directory mtime;
    /// empty/broken overlays cache by workspace file stamp and global plugin-set generation.</summary>
    internal async Task<PluginHostManager> EnsureWorkspaceHostReadyAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var target = ResolveOrMaterializeHost(workspaceRoot, out var normalizedRoot);
        if (!ReferenceEquals(target, this))
        {
            await target.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            if (!target.HasEnabledWorkspacePlugins && normalizedRoot is not null)
            {
                RetireEmptyOverlay(normalizedRoot, target);
                target = this;
            }
        }

        if (ReferenceEquals(target, this))
        {
            bool started;
            lock (_lifecycleGate) started = _starting is not null;
            if (started)
                await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        }

        return target;
    }

    private PluginHostManager ResolveOrMaterializeHost(string? workspaceRoot, out string? normalized)
    {
        normalized = null;
        if (_overlayWorkspaceRoot is not null ||
            _workspaceRegistry is null ||
            string.IsNullOrWhiteSpace(workspaceRoot))
            return this;

        if (!TryNormalizeWorkspaceRoot(workspaceRoot, out var canonical))
            return this;
        normalized = canonical;

        // O(1) hot path: an already-active overlay host owns its own watcher and does not
        // re-scan the plugin tree on every request.
        var currentGlobalGen = Volatile.Read(ref _globalPluginSetGeneration);
        WorkspaceProbeCacheEntry cached;
        bool hasCached;
        lock (_overlayGate)
        {
            if (_overlayHosts.TryGetValue(canonical, out var existing))
                return existing;
            hasCached = _workspaceProbeCache.TryGetValue(canonical, out cached);
        }

        var pluginsRoot = _workspaceRegistry.GetPluginsRootPath(canonical);
        var pluginsDirExists = Directory.Exists(pluginsRoot);
        if (!pluginsDirExists)
        {
            var parentTicks = ReadParentDirWriteTicks(pluginsRoot);
            if (hasCached && !cached.HasPlugins && cached.ParentDirWriteTicks == parentTicks)
                return this;

            lock (_overlayGate)
            {
                _workspaceProbeCache[canonical] = new WorkspaceProbeCacheEntry(
                    currentGlobalGen, parentTicks, FullStamp: null, HasPlugins: false);
            }
            return this;
        }

        // When the plugins directory exists, scan it in one pass so files added inside nested
        // subdirectories are always observed immediately.
        var stamp = PluginDiscovery.TryComputeWorkspacePluginsStamp(pluginsRoot);
        if (stamp is null)
        {
            lock (_overlayGate) _workspaceProbeCache.Remove(canonical);
            return this;
        }

        lock (_overlayGate)
        {
            if (_overlayHosts.TryGetValue(canonical, out var existing))
                return existing;
            if (_workspaceProbeCache.TryGetValue(canonical, out var emptyEntry) &&
                emptyEntry.HasPlugins &&
                emptyEntry.GlobalPluginSetGeneration == currentGlobalGen &&
                string.Equals(emptyEntry.FullStamp, stamp, StringComparison.Ordinal))
                return this;
        }

        return GetOrCreateOverlayHost(canonical, pluginsRoot, currentGlobalGen);
    }

    private PluginHostManager GetOrCreateOverlayHost(
        string normalizedWorkspaceRoot,
        string workspacePluginsRoot,
        long parentGlobalGeneration)
    {
        PluginHostManager created;
        lock (_overlayGate)
        {
            if (_overlaysStopped || _externallyStopped) return this;
            if (_overlayHosts.TryGetValue(normalizedWorkspaceRoot, out var existing))
                return existing;

            var overlayConfig = new PluginHostOverlayConfig(
                normalizedWorkspaceRoot,
                workspacePluginsRoot,
                _workspaceRegistry?.GetPluginDataRoot(normalizedWorkspaceRoot),
                _capabilityQueue.Writer,
                IsContributionsEnabledCore,
                ForwardOverlayApprovalSnapshot,
                BumpGenerationEpoch,
                RetireEmptyOverlay,
                parentGlobalGeneration);
            created = CreateOverlayHost(overlayConfig);
            _overlayHosts[normalizedWorkspaceRoot] = created;
            _workspaceProbeCache.Remove(normalizedWorkspaceRoot);
            _hostsByHostId[created.HostId] = created;
        }

        _ = StartOverlayHostAsync(created, normalizedWorkspaceRoot);
        return created;
    }

    private PluginHostManager CreateOverlayHost(PluginHostOverlayConfig overlay) =>
        new(
            _pluginsRoot,
            _pluginDataRoot,
            _socketPath,
            _denoOptions,
            _modules,
            _sessionRegistry,
            _logger,
            _loggerFactory,
            _timeProvider,
            new FixedMcpWorkspaceRootsSource(overlay.WorkspaceRoot),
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
            overlay: overlay,
            services: _services,
            processSandboxPolicy: _processSandboxPolicy,
            modelCapabilities: _modelCapabilities,
            workspaceRouter: _workspaceRouter,
            permissionAcquirer: _permissionAcquirer,
            lockStore: _lockStore,
            tempRoot: _tempRoot);

    private async Task StartOverlayHostAsync(PluginHostManager child, string workspaceRoot)
    {
        try
        {
            await child.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            EvictFailedOverlay(workspaceRoot, child);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Workspace plugin overlay host for '{WorkspaceRoot}' failed to start.",
                LogText.Escape(workspaceRoot));
            EvictFailedOverlay(workspaceRoot, child);
        }
    }

    private void EvictFailedOverlay(string normalizedWorkspaceRoot, PluginHostManager failed)
    {
        var evicted = false;
        lock (_overlayGate)
        {
            if (_overlayHosts.TryGetValue(normalizedWorkspaceRoot, out var current) &&
                ReferenceEquals(current, failed))
            {
                _overlayHosts.Remove(normalizedWorkspaceRoot);
                _hostsByHostId.TryRemove(failed.HostId, out _);
                evicted = true;
            }
        }

        if (evicted)
        {
            BumpGenerationEpoch();
            TrackRetiringOverlay(failed);
        }
    }

    private void RetireEmptyOverlay(string normalizedWorkspaceRoot, PluginHostManager emptyOverlay)
    {
        lock (_overlayGate)
        {
            if (!_overlayHosts.TryGetValue(normalizedWorkspaceRoot, out var current) ||
                !ReferenceEquals(current, emptyOverlay))
                return;
        }

        var pluginsRoot = _workspaceRegistry?.GetPluginsRootPath(normalizedWorkspaceRoot);
        var stamp = pluginsRoot is not null
            ? PluginDiscovery.TryComputeWorkspacePluginsStamp(pluginsRoot)
            : null;
        var retired = false;
        lock (_overlayGate)
        {
            if (_overlayHosts.TryGetValue(normalizedWorkspaceRoot, out var current) &&
                ReferenceEquals(current, emptyOverlay))
            {
                _overlayHosts.Remove(normalizedWorkspaceRoot);
                _hostsByHostId.TryRemove(emptyOverlay.HostId, out _);
                retired = true;

                if (stamp is not null)
                {
                    _workspaceProbeCache[normalizedWorkspaceRoot] = new WorkspaceProbeCacheEntry(
                        emptyOverlay._overlayGlobalGeneration,
                        ParentDirWriteTicks: 0L,
                        stamp,
                        HasPlugins: true);
                }
                else
                {
                    _workspaceProbeCache.Remove(normalizedWorkspaceRoot);
                }
            }
        }

        if (retired)
        {
            BumpGenerationEpoch();
            TrackRetiringOverlay(emptyOverlay);
        }
    }

    private static long ReadParentDirWriteTicks(string workspacePluginsRoot)
    {
        try
        {
            var parent = Path.GetDirectoryName(workspacePluginsRoot);
            return !string.IsNullOrEmpty(parent) && Directory.Exists(parent)
                ? Directory.GetLastWriteTimeUtc(parent).Ticks
                : 0L;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0L;
        }
    }

    private static bool TryNormalizeWorkspaceRoot(string workspaceRoot, out string normalized)
    {
        try
        {
            normalized = WorkspacePaths.Normalize(workspaceRoot);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private void ForwardOverlayApprovalSnapshot(
        string? workspaceRoot,
        IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)> snapshot)
    {
        ApprovalSnapshotChanged?.Invoke(workspaceRoot, snapshot);
    }

    /// <summary>Retires overlay hosts whose workspaces have been removed from the registry
    /// without eagerly spawning overlays for remaining workspaces.</summary>
    private void PruneRemovedWorkspaceOverlays()
    {
        if (_overlayWorkspaceRoot is not null || _workspaceRegistry is null) return;

        var activeRoots = new HashSet<string>(_workspaceRegistry.ListKnownRoots(), WorkspacePaths.PathComparer);
        List<PluginHostManager>? stale = null;
        lock (_overlayGate)
        {
            foreach (var cachedRoot in _workspaceProbeCache.Keys.ToArray())
            {
                if (!activeRoots.Contains(cachedRoot))
                    _workspaceProbeCache.Remove(cachedRoot);
            }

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
            BumpGenerationEpoch();
            foreach (var overlay in stale)
                TrackRetiringOverlay(overlay);
        }
    }

    private async Task ReloadAllOverlayApprovalsAsync(CancellationToken cancellationToken)
    {
        foreach (var overlay in SnapshotOverlayHosts())
            await overlay.ReloadApprovalsAsync(cancellationToken).ConfigureAwait(false);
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
                LogText.Escape(overlay._overlayWorkspaceRoot ?? string.Empty));
        }
    }

    private async Task StopAllOverlayHostsAsync(CancellationToken shutdownBudget, bool permanent)
    {
        if (_overlayWorkspaceRoot is not null) return;

        PluginHostManager[] overlays;
        Task[] retiring;
        lock (_overlayGate)
        {
            if (permanent)
            {
                _overlaysStopped = true;
                _overlaysToRestore.Clear();
            }
            else if (_overlayHosts.Count > 0)
            {
                foreach (var root in _overlayHosts.Keys)
                {
                    if (!_overlaysToRestore.Contains(root, WorkspacePaths.PathComparer))
                        _overlaysToRestore.Add(root);
                }
            }
            overlays = [.. _overlayHosts.Values];
            _overlayHosts.Clear();
            _workspaceProbeCache.Clear();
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

    private void RestorePreviouslyActiveOverlays()
    {
        if (_overlayWorkspaceRoot is not null || _workspaceRegistry is null) return;

        string[] toRestore;
        lock (_overlayGate)
        {
            if (_overlaysStopped || _externallyStopped || _overlaysToRestore.Count == 0)
            {
                _overlaysToRestore.Clear();
                return;
            }
            toRestore = [.. _overlaysToRestore];
            _overlaysToRestore.Clear();
        }

        foreach (var root in toRestore)
        {
            if (_workspaceRegistry.TryGetByPath(root) is not null)
                ResolveOrMaterializeHost(root, out _);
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
