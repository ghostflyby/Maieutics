using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed class PluginApprovalCoordinator(
    Lock gate,
    SemaphoreSlim reconcile,
    IReadOnlyList<PluginDescriptor> descriptors,
    string pluginDataRoot,
    string? pluginApprovalsPath,
    TimeProvider timeProvider,
    ILogger logger,
    Action invalidateViews,
    Func<HashSet<string>, Task> applySnapshot,
    string? workspaceApprovalsPath = null)
{
    internal string ApprovalsPath { get; } = pluginApprovalsPath ?? DeriveApprovalsPath(pluginDataRoot);

    /// <summary>Optional workspace-scoped approvals file for <see cref="PluginScope.Workspace" />
    /// plugins so workspace approvals stay isolated from user approvals and other workspaces.</summary>
    internal string? WorkspaceApprovalsPath { get; } = workspaceApprovalsPath;
    internal int BlockedCountLock => _approvalStates.Values.Count(static state =>
        state is PluginApprovalState.PendingApproval or PluginApprovalState.BlockedByDependency);

    internal PluginApprovalState StateLock(string pluginId) =>
        _approvalStates.GetValueOrDefault(pluginId, PluginApprovalState.PendingApproval);

    internal string? FingerprintLock(string pluginId) => _declarationFingerprints.GetValueOrDefault(pluginId);

    internal IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)> SnapshotLock()
    {
        var result = new Dictionary<string, (PluginApprovalState, string?)>(_approvalStates.Count, StringComparer.Ordinal);
        foreach (var (id, state) in _approvalStates)
            result[id] = (state, _declarationFingerprints.GetValueOrDefault(id));
        return result;
    }

    /// <summary>Default approvals-file location: beside the plugin data root (the data
    /// root's parent), so a test that relocates only the data root stays isolated.</summary>
    private static string DeriveApprovalsPath(string dataRoot)
    {
        var trimmed = dataRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        return Path.Combine(string.IsNullOrEmpty(parent) ? trimmed : parent, "plugin-approvals.json");
    }

    private PluginApprovalStore _approvalStore = PluginApprovalStore.Empty();
    private PluginApprovalStore _workspaceApprovalStore = PluginApprovalStore.Empty();
    private volatile bool _approvalStoreLoaded;

    private PluginApprovalStore StoreFor(PluginDescriptor descriptor) =>
        descriptor.Scope == PluginScope.Workspace && WorkspaceApprovalsPath is not null
            ? _workspaceApprovalStore
            : _approvalStore;
    /// <summary>Current declaration fingerprint per plugin id, recomputed with the
    /// descriptor set at start and reload.</summary>
    private readonly Dictionary<string, string> _declarationFingerprints =
        new(StringComparer.Ordinal);

    /// <summary>Current approval classification per plugin id. Pending and blocked entries
    /// are excluded from the host config, declaration recording, and extension invokes.</summary>
    private readonly Dictionary<string, PluginApprovalState> _approvalStates =
        new(StringComparer.Ordinal);

    /// <summary>Internal test observability: completes when approval classifications were
    /// recomputed (start, watched reload, approve, revoke). A completed source is handed
    /// back once and a fresh one installed in the same gate section, so a reader that races
    /// the transition still observes that edge.</summary>
    private TaskCompletionSource _approvalsChanged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes on the next approval-classification recomputation. Capture it
    /// before the triggering action and await it under the caller's deadline.</summary>
    internal Task ApprovalsChanged
    {
        get
        {
            lock (gate)
            {
                var changed = _approvalsChanged.Task;
                if (changed.IsCompleted)
                    _approvalsChanged = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                return changed;
            }
        }
    }

    internal async Task<bool> ReloadApprovalFileAsync(CancellationToken cancellationToken)
    {
        await reconcile.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Load outside the gate: the reload's file I/O must not stall unrelated manager state.
            var reloaded = PluginApprovalStore.Load(ApprovalsPath, out var error);
            if (error is { } loadError)
                logger.LogError("Plugin approvals are unavailable after an external edit: {Error}.", loadError);

            PluginApprovalStore? reloadedWorkspace = null;
            if (WorkspaceApprovalsPath is { Length: > 0 } wsPath)
            {
                reloadedWorkspace = PluginApprovalStore.Load(wsPath, out var wsError);
                if (wsError is { } wsLoadError)
                    logger.LogError("Workspace plugin approvals are unavailable after an external edit: {Error}.", wsLoadError);
            }

            HashSet<string> previouslyBlocked;
            lock (gate)
            {
                if (cancellationToken.IsCancellationRequested) return false;
                previouslyBlocked = BlockedIdsLock();
                _approvalStore = reloaded;
                if (reloadedWorkspace is not null) _workspaceApprovalStore = reloadedWorkspace;
                _approvalStoreLoaded = true;
                RecomputeApprovalStatesLock();
            }

            await applySnapshot(previouslyBlocked).ConfigureAwait(false);
            logger.LogInformation(
                "Applied the externally edited plugin approvals file '{ApprovalsPath}'.",
                ApprovalsPath);
            return true;
        }
        finally
        {
            reconcile.Release();
        }
    }

    /// <summary>Loads the approval store once, lazily (constructors stay side-effect
    /// free). An unusable file leaves the empty fail-closed store. A failed rewrite of
    /// a readable legacy file keeps the redacted approvals and reports a warning.</summary>
    internal void EnsureApprovalStoreLoaded()
    {
        if (_approvalStoreLoaded) return;
        lock (gate)
        {
            if (_approvalStoreLoaded) return;
            _approvalStore = PluginApprovalStore.Load(ApprovalsPath, out var error);
            if (error is { } rewriteError && _approvalStore.IsUsable)
                logger.LogWarning("Plugin approvals loaded with a scrub warning: {Error}", rewriteError);
            else if (error is { } loadError)
                logger.LogError("Plugin approvals are unavailable: {Error}.", loadError);

            if (WorkspaceApprovalsPath is { Length: > 0 } wsPath)
            {
                _workspaceApprovalStore = PluginApprovalStore.Load(wsPath, out var wsError);
                if (wsError is { } wsRewriteError && _workspaceApprovalStore.IsUsable)
                    logger.LogWarning("Workspace plugin approvals loaded with a scrub warning: {Error}", wsRewriteError);
                else if (wsError is { } wsLoadError)
                    logger.LogError("Workspace plugin approvals are unavailable: {Error}.", wsLoadError);
            }

            _approvalStoreLoaded = true;
        }
    }

    /// <summary>Whether the plugin's declarations are currently blocked from taking
    /// effect (pending approval, or blocked by a pending transitive dependency).</summary>
    internal bool IsApprovalBlocked(string pluginId)
    {
        lock (gate)
        {
            return IsApprovalBlockedLock(pluginId);
        }
    }

    /// <summary>Called under <c>gate</c>. Internal for the contribution
    /// adapters, which commit their slots under the same gate.</summary>
    internal bool IsApprovalBlockedLock(string pluginId)
    {
        return _approvalStates.GetValueOrDefault(pluginId) is
            PluginApprovalState.PendingApproval or PluginApprovalState.BlockedByDependency;
    }

    /// <summary>The snapshot of blocked plugin ids, for transition detection. Called under
    /// <c>gate</c>.</summary>
    internal HashSet<string> BlockedIdsLock()
    {
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (pluginId, state) in _approvalStates)
        {
            if (state is PluginApprovalState.PendingApproval or PluginApprovalState.BlockedByDependency)
                blocked.Add(pluginId);
        }

        return blocked;
    }

    /// <summary>Recomputes fingerprints and approval classifications for the current
    /// descriptor set: exempt declarations pass, matching persisted fingerprints are
    /// approved, everything else is pending, and pending cascades to transitive dependents
    /// (their own code cannot honor its declarations without the dependency). Called under
    /// <c>gate</c> after the descriptors or the approval store changed.</summary>
    internal void RecomputeApprovalStatesLock()
    {
        // Every approval-bearing transition recomputes classifications under the gate, so
        // completing the signal here covers start, watched reloads, approvals, and revokes.
        // A completed source is handed back once and a fresh one installed: a waiter that
        // races the transition observes that edge instead of waiting for the next one.
        var changed = _approvalsChanged;
        _approvalsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();

        _declarationFingerprints.Clear();
        _approvalStates.Clear();
        foreach (var descriptor in descriptors)
        {
            var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
            _declarationFingerprints[descriptor.Id] = fingerprint;
            if (descriptor.IsBuiltIn)
                _approvalStates[descriptor.Id] = PluginApprovalState.BuiltIn;
            else if (PluginDeclarationFingerprint.IsApprovalExempt(descriptor))
                _approvalStates[descriptor.Id] = PluginApprovalState.Exempt;
            else if (StoreFor(descriptor).TryGet(descriptor.Id, out var record) && record is { } approved &&
                     string.Equals(approved.Fingerprint, fingerprint, StringComparison.Ordinal))
                _approvalStates[descriptor.Id] = PluginApprovalState.Approved;
            else
                _approvalStates[descriptor.Id] = PluginApprovalState.PendingApproval;
        }

        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var descriptor in descriptors)
            {
                if (_approvalStates.GetValueOrDefault(descriptor.Id) is not
                    (PluginApprovalState.Approved or PluginApprovalState.BuiltIn)) continue;
                if (descriptor.Dependencies.Any(dependency =>
                        _approvalStates.GetValueOrDefault(dependency) is
                            PluginApprovalState.PendingApproval or PluginApprovalState.BlockedByDependency))
                {
                    _approvalStates[descriptor.Id] = PluginApprovalState.BlockedByDependency;
                    grew = true;
                }
            }
        }
        invalidateViews();
    }

    /// <summary>Persists an approval for one discovered plugin's current declarations and
    /// activates it — plus any dependents the approval unblocks — without restarting the
    /// host process: each activation ships the plugin's full config as an upsert
    /// <c>plugin.reload</c>. The whole decision runs under <c>reconcile</c>, so a
    /// concurrent watcher reload cannot interleave (a descriptor replaced mid-approve is
    /// re-read and the message reflects the resulting state, never a stranded record
    /// reported as active).</summary>
    /// <exception cref="InvalidOperationException">No discovered plugin matches the id, or
    /// the plugin cannot run in the in-process host.</exception>
    /// <exception cref="IOException">The approval could not be persisted.</exception>
    public async Task<string> ApproveAsync(string pluginId, CancellationToken cancellationToken,
        string? reviewedFingerprint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureApprovalStoreLoaded();
        PluginDescriptor descriptor;
        PluginApprovalState finalState;
        await reconcile.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                descriptor = descriptors.FirstOrDefault(candidate => candidate.Id == pluginId)
                             ?? throw new InvalidOperationException($"No discovered plugin matches '{pluginId}'.");
                if (descriptor.IsBuiltIn)
                    return $"Plugin '{descriptor.Name}' is built in and always active.";
                if (reviewedFingerprint is not null && !string.Equals(
                        _declarationFingerprints.GetValueOrDefault(pluginId), reviewedFingerprint, StringComparison.Ordinal))
                    throw new PluginDeclarationChangedException();
                if (_approvalStates.GetValueOrDefault(pluginId) == PluginApprovalState.Approved)
                    return $"Plugin '{descriptor.Name}' declarations are already approved.";
            }
            if (PluginDeclarationFingerprint.IsApprovalExempt(descriptor))
                return $"Plugin '{descriptor.Name}' declares nothing that requires approval.";
            if (PluginHostManager.RequiresProcessIsolation(descriptor))
                throw new InvalidOperationException(
                    $"Plugin '{pluginId}' requires process isolation (run/ffi grants or isolation=process); " +
                    "the in-process plugin host cannot run it.");

            var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
            StoreFor(descriptor).Set(
                pluginId,
                new PluginApprovalRecord(
                    fingerprint,
                    descriptor.Name,
                    timeProvider.GetUtcNow(),
                    descriptor.Permissions,
                    PluginDeclarationFingerprint.Describe(descriptor)));

            HashSet<string> previouslyBlocked;
            lock (gate)
            {
                previouslyBlocked = BlockedIdsLock();
                RecomputeApprovalStatesLock();
                finalState = _approvalStates.GetValueOrDefault(pluginId);
            }

            await applySnapshot(previouslyBlocked).ConfigureAwait(false);
            logger.LogInformation(
                "Plugin '{PluginId}' ({Scope}{WorkspaceSuffix}) declarations approved (fingerprint {FingerprintPrefix}).",
                LogText.Escape(pluginId),
                descriptor.Scope,
                descriptor.WorkspaceRoot is { Length: > 0 } wsRoot ? $":{wsRoot}" : string.Empty,
                fingerprint[..8]);
        }
        finally
        {
            reconcile.Release();
        }

        return finalState switch
        {
            PluginApprovalState.Approved =>
                $"Approved '{descriptor.Name}' — {descriptor.Workers.Count} worker(s) active.",
            PluginApprovalState.BlockedByDependency =>
                $"Approved '{descriptor.Name}' — its declarations match, but a dependency is still pending approval.",
            _ => throw new PluginDeclarationChangedException(),
        };
    }

    /// <summary>Removes one plugin's persisted approval and stops its workers — plus the
    /// dependents the stop cascade closes — in-process; the plugin returns to pending
    /// until re-approved.</summary>
    /// <exception cref="InvalidOperationException">No discovered plugin matches the id.</exception>
    /// <exception cref="IOException">The approval removal could not be persisted.</exception>
    public async Task<string> RevokeAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureApprovalStoreLoaded();
        PluginDescriptor descriptor;
        await reconcile.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                descriptor = descriptors.FirstOrDefault(candidate => candidate.Id == pluginId)
                             ?? throw new InvalidOperationException($"No discovered plugin matches '{pluginId}'.");
                if (descriptor.IsBuiltIn)
                    return $"Plugin '{descriptor.Name}' is built in; disable it through configuration instead.";
                if (!StoreFor(descriptor).TryGet(pluginId, out _))
                {
                    return IsApprovalBlockedLock(pluginId)
                        ? $"Plugin '{descriptor.Name}' is already unapproved (pending)."
                        : $"Plugin '{descriptor.Name}' has no approval to revoke.";
                }
            }
            HashSet<string> previouslyBlocked;
            lock (gate)
            {
                previouslyBlocked = BlockedIdsLock();
            }

            StoreFor(descriptor).Remove(pluginId);
            lock (gate)
            {
                RecomputeApprovalStatesLock();
            }

            await applySnapshot(previouslyBlocked).ConfigureAwait(false);
        }
        finally
        {
            reconcile.Release();
        }

        logger.LogInformation("Plugin '{PluginId}' approval revoked; workers stopped.", LogText.Escape(pluginId));
        return $"Revoked '{descriptor.Name}' — workers stopped pending re-approval.";
    }

    /// <summary>The approval view of every discovered plugin (classification, requested
    /// versus approved fingerprints, grant summaries), for <c>%plugin list</c> and status
    /// rendering.</summary>
    public IReadOnlyList<PluginApprovalInfo> ListPluginApprovals()
    {
        EnsureApprovalStoreLoaded();
        lock (gate)
        {
            var result = new List<PluginApprovalInfo>(descriptors.Count);
            foreach (var descriptor in descriptors)
            {
                var state = _approvalStates.GetValueOrDefault(descriptor.Id);
                _declarationFingerprints.TryGetValue(descriptor.Id, out var requested);
                StoreFor(descriptor).TryGet(descriptor.Id, out var record);
                result.Add(new PluginApprovalInfo(
                    descriptor.Id,
                    descriptor.Name,
                    state,
                    requested ?? string.Empty,
                    record?.Fingerprint,
                    PluginDeclarationFingerprint.RedactAddressGrants(descriptor.Permissions),
                    record?.Grants,
                    descriptor.Workers.Count,
                    descriptor.IsBuiltIn,
                    descriptor.Scope,
                    descriptor.WorkspaceRoot));
            }

            return result;
        }
    }

    internal PluginDeclarationReview? ReviewDeclaration(string pluginId)
    {
        EnsureApprovalStoreLoaded();
        lock (gate)
        {
            var descriptor = descriptors.FirstOrDefault(candidate => candidate.Id == pluginId);
            if (descriptor is null || !_declarationFingerprints.TryGetValue(pluginId, out var fingerprint))
                return null;
            StoreFor(descriptor).TryGet(pluginId, out var approval);
            var proposed = PluginDeclarationFingerprint.Describe(descriptor);
            var approved = approval is null ? null : approval.Fingerprint == fingerprint
                ? proposed : approval.Declaration ?? PluginDeclarationFingerprint.DescribeGrants(approval.Grants);
            return new(pluginId, descriptor.Name, _approvalStates.GetValueOrDefault(pluginId),
                fingerprint, approval?.Fingerprint, proposed, approved);
        }
    }

}
