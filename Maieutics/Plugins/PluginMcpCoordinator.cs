using System.Collections.Immutable;
using System.Threading.Channels;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal delegate Task<PluginMcpDiscoveryResult> PluginMcpDiscovery(
    PluginRegistration registration,
    CancellationToken cancellationToken);

internal delegate Task<McpServerGeneration> PluginMcpGenerationFactory(
    McpServerDefinition definition,
    CancellationToken cancellationToken);

internal delegate Task<McpServerGeneration> PluginScopedMcpGenerationFactory(
    McpServerDefinition definition,
    string? workspaceRoot,
    CancellationToken cancellationToken);

/// <summary>Identifies one MCP server generation scoped either host-wide (<c>WorkspaceRoot == null</c>)
/// or to one canonical workspace root.</summary>
internal readonly struct McpGenerationKey(string serverId, string? workspaceRoot) : IEquatable<McpGenerationKey>
{
    internal string ServerId { get; } = serverId;

    internal string? WorkspaceRoot { get; } =
        string.IsNullOrWhiteSpace(workspaceRoot) ? null : WorkspacePaths.Normalize(workspaceRoot);

    public bool Equals(McpGenerationKey other) =>
        string.Equals(ServerId, other.ServerId, StringComparison.Ordinal) &&
        WorkspacePaths.Equals(WorkspaceRoot, other.WorkspaceRoot);

    public override bool Equals(object? obj) => obj is McpGenerationKey other && Equals(other);

    public override int GetHashCode()
    {
        var rootHash = WorkspaceRoot is null ? 0 : WorkspacePaths.PathComparer.GetHashCode(WorkspaceRoot);
        return HashCode.Combine(StringComparer.Ordinal.GetHashCode(ServerId), rootHash);
    }
}

internal sealed record PluginMcpDiscoveryResult(
    bool IsSuccess,
    IReadOnlyList<McpServerDefinition> Definitions,
    string? Failure = null)
{
    internal static PluginMcpDiscoveryResult Success(IReadOnlyList<McpServerDefinition> definitions)
    {
        return new PluginMcpDiscoveryResult(true, definitions);
    }

    internal static PluginMcpDiscoveryResult Failed(string failure)
    {
        return new PluginMcpDiscoveryResult(false, [], failure);
    }
}

/// <summary>
///     Serializes plugin MCP discovery revisions and owns the atomically published generation
///     snapshot. Each active registration retains its last successful contribution when a later
///     discovery attempt fails. Revisions are differential: a registration that already carries a
///     contribution and stays in the published set reuses it without re-running discovery (no
///     worker invoke, no manifest re-read); only new registrations — or plugins the publish forced
///     (a trigger or a worker reload, whose exports may return different results over unchanged
///     registration records) — run discovery again. A superseded-but-unapplied revision's forced
///     set is inherited by its successor, so a concurrent plain publish cannot swallow a pending
///     forced re-run. Removed registrations drop their contributions, and a registration whose
///     discovery never succeeded stays "new" so the next revision retries it. Adjuster drops are
///     view-only: the persisted contributions stay raw, so an adjuster that reverts (or re-judges)
///     a drop restores the server on the next revision without re-running discovery.
/// </summary>
internal sealed class PluginMcpCoordinator : IAsyncDisposable
{
    private readonly PluginMcpDiscovery _discovery;
    private readonly Lock _gate = new();
    private readonly PluginScopedMcpGenerationFactory _generationFactory;
    private readonly McpAdjustmentChain? _adjustments;
    private readonly Func<string, string?>? _getPluginWorkspaceRoot;
    private readonly bool _perWorkspaceRoots;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger _logger;
    private readonly List<Task> _retirementObservers = [];

    private readonly Channel<byte> _revisionSignals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private readonly Dictionary<McpGenerationKey, string> _adjustmentFingerprints = [];
    private readonly HashSet<string> _materializedWorkspaces = new(WorkspacePaths.PathComparer);
    private readonly Dictionary<McpGenerationKey, Task<McpServerGeneration?>> _pendingWorkspaceCreations = [];

    /// <summary>The shared empty forced set for plain differential publishes.</summary>
    private static readonly IReadOnlySet<string> NoForcedPlugins = new HashSet<string>(StringComparer.Ordinal);

    private IReadOnlyDictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>> _contributions =
        new Dictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>>();

    private IReadOnlyDictionary<McpGenerationKey, McpServerDefinition> _definitions =
        new Dictionary<McpGenerationKey, McpServerDefinition>();

    private Task? _disposal;
    private int _disposeState;

    private Dictionary<McpGenerationKey, McpServerGeneration> _generations = [];

    private RegistryRevision? _latestRevision;
    private long _nextRevision;
    private Task _refreshLoop = Task.CompletedTask;
    private int _startState;

    internal PluginMcpCoordinator(
        PluginMcpDiscovery discovery,
        PluginMcpGenerationFactory generationFactory,
        ILogger logger,
        McpAdjustmentChain? adjustments = null)
        : this(
            discovery,
            (definition, _, cancellationToken) => generationFactory(definition, cancellationToken),
            logger,
            adjustments,
            getPluginWorkspaceRoot: null,
            perWorkspaceRoots: false)
    {
    }

    internal PluginMcpCoordinator(
        PluginMcpDiscovery discovery,
        PluginScopedMcpGenerationFactory generationFactory,
        ILogger logger,
        McpAdjustmentChain? adjustments = null,
        Func<string, string?>? getPluginWorkspaceRoot = null,
        bool perWorkspaceRoots = false)
    {
        _discovery = discovery;
        _generationFactory = generationFactory;
        _logger = logger;
        _adjustments = adjustments;
        _getPluginWorkspaceRoot = getPluginWorkspaceRoot;
        _perWorkspaceRoots = perWorkspaceRoots;
    }

    internal void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
        if (Interlocked.Exchange(ref _startState, 1) != 0) return;

        _refreshLoop = RunRefreshLoopAsync();
    }

    /// <summary>Plain differential publish: registrations new to the published set run
    /// discovery, unchanged ones reuse their contributions, removed ones drop them.</summary>
    internal void PublishRegistry(IReadOnlyList<PluginRegistration> registrations)
    {
        EnqueueRegistry(registrations, NoForcedPlugins);
    }

    /// <summary>Forced differential publish: same registration diff, plus re-discovery of
    /// every registration owned by <paramref name="forcedPlugins"/> — the trigger and
    /// worker-reload form (the plugin's exports must re-run even though its registration
    /// records are unchanged).</summary>
    internal void PublishRegistry(
        IReadOnlyList<PluginRegistration> registrations,
        IReadOnlySet<string> forcedPlugins)
    {
        EnqueueRegistry(registrations, forcedPlugins);
    }

    internal Task<bool> PublishRegistryAsync(IReadOnlyList<PluginRegistration> registrations)
    {
        return EnqueueRegistry(registrations, NoForcedPlugins).Completion.Task;
    }

    internal Task<bool> PublishRegistryAsync(
        IReadOnlyList<PluginRegistration> registrations,
        IReadOnlySet<string> forcedPlugins)
    {
        return EnqueueRegistry(registrations, forcedPlugins).Completion.Task;
    }

    /// <summary>Re-runs every registration's discovery and reconnects every published MCP
    /// server, even when a definition's generation key is unchanged — the explicit reload
    /// behind the frontend's management surface. Returns whether the refresh applied.</summary>
    internal Task<bool> RefreshAsync(IReadOnlyList<PluginRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        var forced = registrations
            .Select(static registration => registration.PluginId)
            .ToHashSet(StringComparer.Ordinal);
        return EnqueueRegistry(registrations, forced, recreateGenerations: true).Completion.Task;
    }

    private RegistryRevision EnqueueRegistry(
        IReadOnlyList<PluginRegistration> registrations,
        IReadOnlySet<string> forcedPlugins,
        bool recreateGenerations = false)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(forcedPlugins);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
        if (Volatile.Read(ref _startState) == 0)
            throw new InvalidOperationException("The plugin MCP coordinator has not been started.");

        var normalized = registrations
            .Distinct()
            .OrderBy(static registration => registration.PluginId, StringComparer.Ordinal)
            .ThenBy(static registration => registration.ExportName, StringComparer.Ordinal)
            .ToImmutableArray();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegistryRevision revision;
        RegistryRevision? superseded;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            superseded = _latestRevision;
            // A superseded revision that never applied keeps its forced plugins owed:
            // the successor inherits them, or a plain publish would differential-skip
            // the forced registrations back to their stale contributions and silently
            // drop the "re-run this plugin" semantics (the trigger/reload contract).
            // A revision that did apply has no debt — its fresh results are already
            // the contributions the successor seeds from.
            var effectiveForced = forcedPlugins;
            if (superseded is not null &&
                !superseded.Completion.Task.IsCompleted &&
                superseded.ForcedPlugins.Count > 0)
            {
                var inherited = new HashSet<string>(forcedPlugins, StringComparer.Ordinal);
                inherited.UnionWith(superseded.ForcedPlugins);
                effectiveForced = inherited;
            }

            revision = new RegistryRevision(
                Interlocked.Increment(ref _nextRevision),
                normalized,
                effectiveForced,
                recreateGenerations || (superseded is { RecreateGenerations: true } &&
                                        !superseded.Completion.Task.IsCompleted),
                completion);
            _latestRevision = revision;
        }

        superseded?.Completion.TrySetResult(false);
        if (!_revisionSignals.Writer.TryWrite(0) && Volatile.Read(ref _disposeState) != 0)
            completion.TrySetResult(false);

        return revision;
    }

    /// <summary>Internal test observability: completes when the most recently enqueued
    /// registry revision has been applied (or superseded by a later one). Capture it right
    /// after publishing to await that revision's effect instead of polling the published
    /// surface; a revision that already settled returns a completed task.</summary>
    internal Task RegistryReconciled
    {
        get
        {
            lock (_gate)
            {
                return _latestRevision?.Completion.Task ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>Lazily connects any visible global <c>RootsEnabled</c> MCP servers for
    /// <paramref name="workspaceRoot" /> so each workspace owns a dedicated MCP client session
    /// with a fixed root. Concurrent callers for the same <c>(serverId, workspaceRoot)</c>
    /// share one connection attempt; caller cancellation cancels waiting only.</summary>
    internal async Task EnsureWorkspaceGenerationsAsync(
        string? workspaceRoot,
        Func<string, bool>? isPluginVisible = null,
        CancellationToken cancellationToken = default)
    {
        if (!_perWorkspaceRoots || string.IsNullOrWhiteSpace(workspaceRoot)) return;
        cancellationToken.ThrowIfCancellationRequested();

        var normalized = WorkspacePaths.Normalize(workspaceRoot);
        List<Task<McpServerGeneration?>> pending = [];
        List<(McpGenerationKey Key, McpServerDefinition Definition, TaskCompletionSource<McpServerGeneration?> Completion)> toStart = [];

        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            _materializedWorkspaces.Add(normalized);

            var visibleGlobalIds = ComputeVisibleServerKeysLock(isPluginVisible, normalized);
            foreach (var (definitionKey, definition) in _definitions)
            {
                if (definitionKey.WorkspaceRoot is not null || !definition.RootsEnabled) continue;
                if (visibleGlobalIds is not null && !visibleGlobalIds.Contains(definitionKey)) continue;

                var targetKey = new McpGenerationKey(definition.Id, normalized);
                if (_generations.ContainsKey(targetKey)) continue;

                if (_pendingWorkspaceCreations.TryGetValue(targetKey, out var inflight))
                {
                    pending.Add(inflight);
                    continue;
                }

                var tcs = new TaskCompletionSource<McpServerGeneration?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingWorkspaceCreations[targetKey] = tcs.Task;
                toStart.Add((targetKey, definition, tcs));
                pending.Add(tcs.Task);
            }
        }

        foreach (var (key, definition, completion) in toStart)
            _ = RunWorkspaceGenerationCreationAsync(key, definition, completion, _lifetime.Token);

        if (pending.Count == 0) return;
        await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunWorkspaceGenerationCreationAsync(
        McpGenerationKey key,
        McpServerDefinition definition,
        TaskCompletionSource<McpServerGeneration?> completion,
        CancellationToken lifetimeToken)
    {
        McpServerGeneration? created = null;
        try
        {
            created = await _generationFactory(definition, key.WorkspaceRoot, lifetimeToken)
                .ConfigureAwait(false);

            var committed = false;
            lock (_gate)
            {
                _pendingWorkspaceCreations.Remove(key);
                var globalKey = new McpGenerationKey(definition.Id, null);
                if (Volatile.Read(ref _disposeState) == 0 &&
                    _definitions.TryGetValue(globalKey, out var current) &&
                    current.RootsEnabled &&
                    string.Equals(current.GenerationKey, definition.GenerationKey, StringComparison.Ordinal) &&
                    !_generations.ContainsKey(key))
                {
                    _generations[key] = created;
                    if (_adjustments is not null)
                        _adjustmentFingerprints[key] = _adjustments.FingerprintFor(created.Id);
                    committed = true;
                }
            }

            if (!committed)
            {
                await created.Retire().ConfigureAwait(false);
                completion.TrySetResult(null);
                return;
            }

            completion.TrySetResult(created);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
            lock (_gate) _pendingWorkspaceCreations.Remove(key);
            if (created is not null) await created.Retire().ConfigureAwait(false);
            completion.TrySetResult(null);
        }
        catch (Exception exception)
        {
            lock (_gate) _pendingWorkspaceCreations.Remove(key);
            if (created is not null) await created.Retire().ConfigureAwait(false);
            _logger.LogWarning(
                exception,
                "Plugin-discovered MCP server '{ServerId}' could not connect for workspace '{WorkspaceRoot}'.",
                definition.Id,
                key.WorkspaceRoot);
            completion.TrySetResult(null);
        }
    }

    /// <summary>Retires per-workspace MCP connections for workspaces that no longer exist.</summary>
    internal void PruneMissingWorkspaces(IReadOnlyCollection<string> knownWorkspaceRoots)
    {
        var known = new HashSet<string>(knownWorkspaceRoots.Select(WorkspacePaths.Normalize), WorkspacePaths.PathComparer);
        List<McpServerGeneration> retired = [];
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            foreach (var materialized in _materializedWorkspaces.ToArray())
            {
                if (!known.Contains(materialized))
                    _materializedWorkspaces.Remove(materialized);
            }

            foreach (var (key, generation) in _generations.ToArray())
            {
                if (key.WorkspaceRoot is null || known.Contains(key.WorkspaceRoot)) continue;
                // Only prune global roots-enabled connections here; workspace-plugin servers are
                // reconciled through plugin discovery.
                if (_definitions.ContainsKey(key)) continue;
                _generations.Remove(key);
                _adjustmentFingerprints.Remove(key);
                retired.Add(generation);
            }
        }

        foreach (var generation in retired) TrackRetirement(generation);
    }

    internal async Task<IReadOnlyList<McpServerGeneration.McpServerLease>> AcquireLeasesAsync(
        string? workspaceRoot,
        Func<string, bool>? isPluginVisible = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureWorkspaceGenerationsAsync(workspaceRoot, isPluginVisible, cancellationToken)
            .ConfigureAwait(false);
        return AcquireLeases(isPluginVisible, workspaceRoot);
    }

    internal IReadOnlyList<McpServerGeneration.McpServerLease> AcquireLeases(
        Func<string, bool>? isPluginVisible = null,
        string? workspaceRoot = null)
    {
        var snapshot = SnapshotGenerations(isPluginVisible, workspaceRoot);
        var leases = new List<McpServerGeneration.McpServerLease>(snapshot.Count);
        foreach (var generation in snapshot)
            if (generation.TryAcquire() is { } lease)
                leases.Add(lease);

        return leases;
    }

    /// <summary>Status snapshot of the published MCP servers, ordered by id: reconnecting
    /// generations report the reconnecting state with an empty tool list. Disposed
    /// coordinators report nothing.</summary>
    internal IReadOnlyList<MaieuticsMcpServerInfo> GetServerInfos(
        Func<string, bool>? isPluginVisible = null,
        string? workspaceRoot = null)
    {
        var snapshot = SnapshotGenerations(isPluginVisible, workspaceRoot);
        return snapshot.Select(static generation => generation.GetInfo()).ToArray();
    }

    /// <summary>The published generations for resource access (ADR 0026 decision 3),
    /// ordered by id. A retired generation keeps answering reads with the typed
    /// unavailable error until the caller releases it, so a racy snapshot is safe.</summary>
    internal IReadOnlyList<McpServerGeneration> SnapshotGenerations(
        Func<string, bool>? isPluginVisible = null,
        string? workspaceRoot = null)
    {
        var normalizedWorkspace = string.IsNullOrWhiteSpace(workspaceRoot)
            ? null
            : WorkspacePaths.Normalize(workspaceRoot);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return [];

            var visibleKeys = ComputeVisibleServerKeysLock(isPluginVisible, normalizedWorkspace);
            var results = new List<McpServerGeneration>();
            foreach (var (key, generation) in _generations)
            {
                if (!MatchesWorkspace(key, normalizedWorkspace)) continue;
                if (visibleKeys is not null &&
                    !visibleKeys.Contains(key) &&
                    !(key.WorkspaceRoot is not null && visibleKeys.Contains(new McpGenerationKey(key.ServerId, null))))
                    continue;
                results.Add(generation);
            }

            results.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
            return results;
        }
    }

    private HashSet<McpGenerationKey>? ComputeVisibleServerKeysLock(
        Func<string, bool>? isPluginVisible,
        string? normalizedWorkspace)
    {
        if (isPluginVisible is null) return null;
        var visible = new HashSet<McpGenerationKey>();
        foreach (var (registration, definitions) in _contributions)
        {
            if (!isPluginVisible(registration.PluginId)) continue;
            var ownerWorkspace = NormalizeOwnerWorkspace(_getPluginWorkspaceRoot?.Invoke(registration.PluginId));
            if (ownerWorkspace is not null &&
                (normalizedWorkspace is null || !WorkspacePaths.Equals(ownerWorkspace, normalizedWorkspace)))
                continue;
            foreach (var definition in definitions)
                visible.Add(new McpGenerationKey(definition.Id, ownerWorkspace));
        }

        return visible;
    }

    private static bool MatchesWorkspace(McpGenerationKey key, string? normalizedWorkspace)
    {
        if (key.WorkspaceRoot is null) return true;
        return normalizedWorkspace is not null && WorkspacePaths.Equals(key.WorkspaceRoot, normalizedWorkspace);
    }

    private static string? NormalizeOwnerWorkspace(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : WorkspacePaths.Normalize(raw);

    public ValueTask DisposeAsync()
    {
        Task task;
        lock (_gate)
        {
            if (_disposal is null)
            {
                Volatile.Write(ref _disposeState, 1);
                _disposal = DisposeCoreAsync();
            }

            task = _disposal;
        }

        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        _revisionSignals.Writer.TryComplete();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _refreshLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }

        Task[] pendingCreations;
        lock (_gate)
        {
            pendingCreations = _pendingWorkspaceCreations.Values.Cast<Task>().ToArray();
        }

        if (pendingCreations.Length > 0)
            await Task.WhenAll(pendingCreations).ConfigureAwait(false);

        McpServerGeneration[] active;
        RegistryRevision? pending;
        lock (_gate)
        {
            active = _generations.Values.ToArray();
            _generations = [];
            _definitions = new Dictionary<McpGenerationKey, McpServerDefinition>();
            _contributions = new Dictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>>();
            _materializedWorkspaces.Clear();
            _adjustmentFingerprints.Clear();
            pending = _latestRevision;
            _latestRevision = null;
        }

        pending?.Completion.TrySetResult(false);
        foreach (var generation in active) TrackRetirement(generation);

        Task[] retirements;
        lock (_gate)
        {
            retirements = _retirementObservers.ToArray();
        }

        await Task.WhenAll(retirements).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task RunRefreshLoopAsync()
    {
        try
        {
            await foreach (var signal in _revisionSignals.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                if (signal != 0) continue;
                while (_revisionSignals.Reader.TryRead(out _))
                {
                }

                RegistryRevision? revision;
                lock (_gate)
                {
                    revision = _latestRevision;
                }

                if (revision is null || revision.Completion.Task.IsCompleted) continue;

                var applied = false;
                try
                {
                    applied = await ReconcileRevisionAsync(revision, _lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Plugin MCP registry revision {Revision} could not be applied; the previous snapshot remains active.",
                        revision.Number);
                }
                finally
                {
                    revision.Completion.TrySetResult(applied);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> ReconcileRevisionAsync(
        RegistryRevision revision,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>> previousContributions;
        lock (_gate)
        {
            previousContributions = _contributions;
        }

        var active = revision.Registrations.ToHashSet();
        var candidateContributions = previousContributions
            .Where(pair => active.Contains(pair.Key))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value);
        foreach (var registration in revision.Registrations)
        {
            if (!IsCurrent(revision)) return false;

            // Differential skip: a registration the last published revision already
            // resolved keeps its contribution unless this publish forced its plugin.
            // Discovery (a worker invoke or a manifest re-read) runs only for new,
            // forced, or never-yet-succeeded registrations.
            if (!revision.ForcedPlugins.Contains(registration.PluginId) &&
                candidateContributions.TryGetValue(registration, out _))
                continue;

            try
            {
                var result = await _discovery(registration, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    candidateContributions[registration] = result.Definitions.ToArray();
                    continue;
                }

                _logger.LogWarning(
                    "Plugin '{PluginId}' export '{ExportName}' MCP discovery failed ({Failure}); its previous contribution remains active.",
                    registration.PluginId,
                    registration.ExportName,
                    result.Failure ?? "unknown_failure");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Plugin '{PluginId}' export '{ExportName}' MCP discovery raised an unexpected failure; its previous contribution remains active.",
                    registration.PluginId,
                    registration.ExportName);
            }
        }

        if (!IsCurrent(revision)) return false;

        // The adjustment chain folds the composed view before the merge: adjusters
        // run in dependency-topological order, each seeing only its declared
        // dependencies' servers, and drops remove servers from the view that
        // downstream adjusters and the merge see (ADR 0034). Drops are a property
        // of the composed view, never of the discovery results: the filtered set
        // feeds only this revision's merge and generations, while the persisted
        // contributions stay raw — so a later revision whose adjusters no longer
        // drop the server restores it without re-running discovery.
        var mergeContributions = candidateContributions;
        if (_adjustments is not null)
        {
            var view = candidateContributions
                .SelectMany(pair => pair.Value.Select(definition =>
                    (Owner: pair.Key.PluginId, ServerId: definition.Id, definition.Transport)))
                .ToList();
            if (view.Count > 0)
            {
                var dropped = await _adjustments.FoldCompositionAsync(view, cancellationToken)
                    .ConfigureAwait(false);
                if (dropped.Count > 0)
                {
                    mergeContributions = candidateContributions.ToDictionary(
                        static pair => pair.Key,
                        pair => (IReadOnlyList<McpServerDefinition>)pair.Value
                            .Where(definition => !dropped.Contains(definition.Id))
                            .ToArray());
                }
            }
        }

        if (!TryMergeDefinitions(mergeContributions, out var definitions)) return false;

        return await ReconcileGenerationsAsync(
                revision,
                candidateContributions,
                definitions,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private bool TryMergeDefinitions(
        IReadOnlyDictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>> contributionSets,
        out IReadOnlyDictionary<McpGenerationKey, McpServerDefinition> definitions)
    {
        var merged = new Dictionary<McpGenerationKey, McpServerDefinition>();
        var ordered = contributionSets
            .SelectMany(pair =>
            {
                var ownerWorkspace = NormalizeOwnerWorkspace(_getPluginWorkspaceRoot?.Invoke(pair.Key.PluginId));
                return pair.Value.Select(definition => (OwnerWorkspace: ownerWorkspace, Definition: definition));
            })
            .OrderBy(static item => item.OwnerWorkspace is null ? 0 : 1)
            .ThenBy(static item => item.Definition.Id, StringComparer.Ordinal)
            .ThenBy(static item => item.OwnerWorkspace ?? string.Empty, WorkspacePaths.PathComparer);

        foreach (var (ownerWorkspace, definition) in ordered)
        {
            var key = new McpGenerationKey(definition.Id, ownerWorkspace);
            if (ownerWorkspace is not null &&
                merged.TryGetValue(new McpGenerationKey(definition.Id, null), out var globalExisting) &&
                !string.Equals(globalExisting.GenerationKey, definition.GenerationKey, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Workspace MCP discovery produced a conflicting definition for global server '{ServerId}'; the previous snapshot remains active.",
                    definition.Id);
                definitions = new Dictionary<McpGenerationKey, McpServerDefinition>();
                return false;
            }

            if (!merged.TryGetValue(key, out var existing))
            {
                merged.Add(key, definition);
                continue;
            }

            if (string.Equals(existing.GenerationKey, definition.GenerationKey, StringComparison.Ordinal)) continue;

            _logger.LogWarning(
                "Plugin MCP discovery produced conflicting definitions for server '{ServerId}'; the previous snapshot remains active.",
                definition.Id);
            definitions = new Dictionary<McpGenerationKey, McpServerDefinition>();
            return false;
        }

        definitions = merged;
        return true;
    }

    private async Task<bool> ReconcileGenerationsAsync(
        RegistryRevision revision,
        IReadOnlyDictionary<PluginRegistration, IReadOnlyList<McpServerDefinition>> candidateContributions,
        IReadOnlyDictionary<McpGenerationKey, McpServerDefinition> definitions,
        CancellationToken cancellationToken)
    {
        Dictionary<McpGenerationKey, McpServerGeneration> previous;
        string[] materializedWorkspaces;
        lock (_gate)
        {
            previous = new Dictionary<McpGenerationKey, McpServerGeneration>(_generations);
            materializedWorkspaces = [.. _materializedWorkspaces];
        }

        var desired = new List<(McpGenerationKey Key, McpServerDefinition Definition)>();
        foreach (var (key, definition) in definitions)
        {
            if (key.WorkspaceRoot is not null)
            {
                desired.Add((key, definition));
            }
            else if (!_perWorkspaceRoots || !definition.RootsEnabled)
            {
                desired.Add((key, definition));
            }
            else
            {
                foreach (var workspaceRoot in materializedWorkspaces)
                {
                    if (!Directory.Exists(workspaceRoot)) continue;
                    desired.Add((new McpGenerationKey(definition.Id, workspaceRoot), definition));
                }
            }
        }

        var next = new Dictionary<McpGenerationKey, McpServerGeneration>();
        var created = new List<McpServerGeneration>();
        try
        {
            foreach (var (key, definition) in desired)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!revision.RecreateGenerations &&
                    previous.TryGetValue(key, out var existing) &&
                    string.Equals(existing.GenerationKey, definition.GenerationKey, StringComparison.Ordinal))
                {
                    next[key] = existing;
                    continue;
                }

                var generation = await _generationFactory(definition, key.WorkspaceRoot, cancellationToken)
                    .ConfigureAwait(false);
                created.Add(generation);
                next[key] = generation;
            }
        }
        catch
        {
            await RetireCreatedAsync(created).ConfigureAwait(false);
            throw;
        }

        if (!IsCurrent(revision))
        {
            await RetireCreatedAsync(created).ConfigureAwait(false);
            return false;
        }

        McpServerGeneration[] retired;
        var published = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_latestRevision, revision) || Volatile.Read(ref _disposeState) != 0)
            {
                retired = [];
            }
            else
            {
                // Preserve any per-workspace generation lazily materialized while this revision ran
                // if its definition remained unchanged and this revision did not force recreation.
                if (!revision.RecreateGenerations)
                {
                    foreach (var (liveKey, liveGen) in _generations)
                    {
                        if (next.ContainsKey(liveKey) || liveKey.WorkspaceRoot is null) continue;
                        var globalKey = new McpGenerationKey(liveKey.ServerId, null);
                        if (definitions.TryGetValue(globalKey, out var globalDef) &&
                            globalDef.RootsEnabled &&
                            string.Equals(liveGen.GenerationKey, globalDef.GenerationKey, StringComparison.Ordinal) &&
                            Directory.Exists(liveKey.WorkspaceRoot))
                        {
                            next[liveKey] = liveGen;
                        }
                    }
                }

                var retained = next.Values.ToHashSet(ReferenceEqualityComparer.Instance);
                retired = _generations.Values.Where(generation => !retained.Contains(generation)).ToArray();
                _generations = next;
                _definitions = definitions;
                _contributions = candidateContributions;
                published = true;
            }
        }

        if (!published)
        {
            await RetireCreatedAsync(created).ConfigureAwait(false);
            return false;
        }

        // A retained generation whose adjuster chain changed re-projects its tool
        // surface over the live connection; freshly created generations already
        // projected with the current chain (ADR 0034).
        if (_adjustments is not null)
        {
            var createdSet = created.ToHashSet(ReferenceEqualityComparer.Instance);
            var pendingRefresh = new List<McpServerGeneration>();
            lock (_gate)
            {
                foreach (var (key, generation) in next)
                {
                    var fingerprint = _adjustments.FingerprintFor(generation.Id);
                    if (createdSet.Contains(generation))
                    {
                        _adjustmentFingerprints[key] = fingerprint;
                        continue;
                    }

                    if (_adjustmentFingerprints.TryGetValue(key, out var stored) &&
                        string.Equals(stored, fingerprint, StringComparison.Ordinal))
                        continue;
                    _adjustmentFingerprints[key] = fingerprint;
                    pendingRefresh.Add(generation);
                }
            }

            foreach (var generation in pendingRefresh)
            {
                _logger.LogInformation(
                    "The adjustment chain changed for server '{ServerId}'; its tool surface will be re-projected.",
                    generation.Id);
                generation.RequestToolRefresh();
            }
        }

        foreach (var generation in retired) TrackRetirement(generation);
        return true;
    }

    private bool IsCurrent(RegistryRevision revision)
    {
        lock (_gate)
        {
            return Volatile.Read(ref _disposeState) == 0 && ReferenceEquals(_latestRevision, revision);
        }
    }

    private void TrackRetirement(McpServerGeneration generation)
    {
        var observer = ObserveRetirementAsync(generation);
        lock (_gate)
        {
            _retirementObservers.RemoveAll(static task => task.IsCompleted);
            _retirementObservers.Add(observer);
        }
    }

    private async Task ObserveRetirementAsync(McpServerGeneration generation)
    {
        try
        {
            await generation.Retire().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Plugin-discovered MCP server '{ServerId}' failed to retire.",
                generation.Id);
        }
    }

    private static Task RetireCreatedAsync(IReadOnlyList<McpServerGeneration> generations)
    {
        return Task.WhenAll(generations.Select(static generation => generation.Retire()));
    }

    private sealed record RegistryRevision(
        long Number,
        ImmutableArray<PluginRegistration> Registrations,
        IReadOnlySet<string> ForcedPlugins,
        bool RecreateGenerations,
        TaskCompletionSource<bool> Completion);
}
