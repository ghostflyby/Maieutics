using System.Collections.Concurrent;
using System.Net.WebSockets;

namespace Maieutics.Plugins;

internal sealed record FrontendActorRelayTarget(
    PluginHostManager Host,
    WebSocket HostSocket,
    string PluginId,
    string EndpointName,
    string WorkerExportName,
    string ActorExportName,
    string Fingerprint,
    string? WorkspaceRoot,
    long PluginLifecycleVersion,
    CancellationToken HostLifetime);

internal sealed partial class PluginHostManager
{
    private readonly ConcurrentDictionary<string, FrontendActorRelayRegistration> _activeRelays =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginPageLease> _activePageLeases =
        new(StringComparer.Ordinal);

    internal sealed class PluginPageLease : IDisposable
    {
        private readonly PluginHostManager _owner;
        private readonly TaskCompletionSource<string> _revoked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        internal PluginPageLease(
            PluginHostManager owner,
            string leaseId,
            string pluginId,
            string? workspaceRoot,
            string fingerprint)
        {
            _owner = owner;
            LeaseId = leaseId;
            PluginId = pluginId;
            WorkspaceRoot = workspaceRoot;
            Fingerprint = fingerprint;
        }

        internal string LeaseId { get; }
        internal string PluginId { get; }
        internal string? WorkspaceRoot { get; }
        internal string Fingerprint { get; }
        internal Task<string> Revoked => _revoked.Task;

        internal void SignalRevoked(string reason) => _revoked.TrySetResult(reason);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner._activePageLeases.TryRemove(KeyValuePair.Create(LeaseId, this));
            _revoked.TrySetResult("disposed");
        }
    }

    internal PluginPageLease? AcquireOwnPluginPageLease(
        string pluginId,
        string? callerWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        var effectiveWorkspace = callerWorkspaceRoot ?? _overlayWorkspaceRoot;
        if (!IsContributionsEnabledCore(effectiveWorkspace)) return null;

        string? fingerprint;
        long lifecycleVersion;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(effectiveWorkspace) || _lifetime.IsCancellationRequested)
                return null;
            var descriptor = TryGetDescriptorLock(pluginId);
            if (descriptor is null ||
                !descriptor.Scope.IsVisibleToWorkspace(descriptor.WorkspaceRoot, effectiveWorkspace) ||
                !IsPluginActiveLock(descriptor))
                return null;
            var state = _approvals.StateLock(pluginId);
            if (state is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn))
                return null;
            fingerprint = _approvals.FingerprintLock(pluginId);
            if (string.IsNullOrEmpty(fingerprint)) return null;
            lifecycleVersion = PluginLifecycleLock(pluginId);
        }

        var leaseId = Guid.NewGuid().ToString("N");
        var lease = new PluginPageLease(this, leaseId, pluginId, effectiveWorkspace, fingerprint);
        if (!_activePageLeases.TryAdd(leaseId, lease))
            return null;

        var valid = false;
        lock (_gate)
        {
            var descriptor = TryGetDescriptorLock(pluginId);
            var state = _approvals.StateLock(pluginId);
            valid = IsContributionsEnabledLock(effectiveWorkspace) &&
                    !_lifetime.IsCancellationRequested &&
                    descriptor is not null &&
                    IsPluginActiveLock(descriptor) &&
                    state is PluginApprovalState.Approved or PluginApprovalState.BuiltIn &&
                    string.Equals(_approvals.FingerprintLock(pluginId), fingerprint, StringComparison.Ordinal) &&
                    PluginLifecycleLock(pluginId) == lifecycleVersion;
        }

        if (!valid)
        {
            lease.Dispose();
            return null;
        }

        return lease;
    }

    internal sealed class FrontendActorRelayRegistration : IDisposable
    {
        private readonly PluginHostManager _owner;
        private readonly Action<ActorWireHeader, byte[]> _onFrame;
        private readonly TaskCompletionSource<string> _revoked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        internal FrontendActorRelayRegistration(
            PluginHostManager owner,
            string relayId,
            string pluginId,
            string? workspaceRoot,
            string fingerprint,
            Action<ActorWireHeader, byte[]> onFrame)
        {
            _owner = owner;
            RelayId = relayId;
            PluginId = pluginId;
            WorkspaceRoot = workspaceRoot;
            Fingerprint = fingerprint;
            _onFrame = onFrame;
        }

        internal string RelayId { get; }
        internal string PluginId { get; }
        internal string? WorkspaceRoot { get; }
        internal string Fingerprint { get; }
        internal Task<string> Revoked => _revoked.Task;

        internal void DeliverFrame(ActorWireHeader header, byte[] payload)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _onFrame(header, payload);
        }

        internal void SignalRevoked(string reason) => _revoked.TrySetResult(reason);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner._activeRelays.TryRemove(KeyValuePair.Create(RelayId, this));
            _revoked.TrySetResult("disposed");
        }
    }

    internal async Task<FrontendActorRelayTarget?> ResolveOwnFrontendActorTargetAsync(
        string pluginId,
        string endpointName,
        string? callerWorkspaceRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(endpointName))
            return null;

        var initial = TrySnapshotFrontendActorTarget(pluginId, endpointName, callerWorkspaceRoot, out var needsConnect);
        if (initial is not null) return initial;
        if (!needsConnect) return null;

        CancellationToken hostToken;
        lock (_lifecycleGate)
        {
            if (_stopping is not null || _externallyStopped) return null;
            hostToken = _lifetime.Token;
        }

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostToken);
        waitCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await _connection.WhenConnected.WaitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        return TrySnapshotFrontendActorTarget(pluginId, endpointName, callerWorkspaceRoot, out _);
    }

    private FrontendActorRelayTarget? TrySnapshotFrontendActorTarget(
        string pluginId,
        string endpointName,
        string? callerWorkspaceRoot,
        out bool needsConnect)
    {
        needsConnect = false;
        var effectiveWorkspace = callerWorkspaceRoot ?? _overlayWorkspaceRoot;
        if (!IsContributionsEnabledCore(effectiveWorkspace)) return null;

        PluginDescriptor? descriptor;
        PluginFrontendActorDescriptor? endpoint;
        string? fingerprint;
        long lifecycleVersion;
        CancellationToken hostLifetime;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(effectiveWorkspace) || _lifetime.IsCancellationRequested)
                return null;
            descriptor = TryGetDescriptorLock(pluginId);
            if (descriptor is null ||
                !descriptor.Scope.IsVisibleToWorkspace(descriptor.WorkspaceRoot, effectiveWorkspace) ||
                !IsPluginActiveLock(descriptor))
                return null;
            var state = _approvals.StateLock(pluginId);
            if (state is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn))
                return null;
            fingerprint = _approvals.FingerprintLock(pluginId);
            if (string.IsNullOrEmpty(fingerprint)) return null;
            endpoint = descriptor.FrontendActors
                .FirstOrDefault(candidate => string.Equals(candidate.Name, endpointName, StringComparison.Ordinal));
            if (endpoint is null) return null;
            lifecycleVersion = PluginLifecycleLock(pluginId);
            hostLifetime = _lifetime.Token;
        }

        var socket = _connection.Socket;
        if (socket is not { State: WebSocketState.Open })
        {
            needsConnect = true;
            return null;
        }

        return new FrontendActorRelayTarget(
            this,
            socket,
            pluginId,
            endpoint.Name,
            endpoint.Worker,
            endpoint.Actor,
            fingerprint,
            effectiveWorkspace,
            lifecycleVersion,
            hostLifetime);
    }

    internal FrontendActorRelayRegistration? RegisterRelaySession(
        FrontendActorRelayTarget target,
        string relayId,
        Action<ActorWireHeader, byte[]> onFrame)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(relayId);
        ArgumentNullException.ThrowIfNull(onFrame);

        var registration = new FrontendActorRelayRegistration(
            this,
            relayId,
            target.PluginId,
            target.WorkspaceRoot,
            target.Fingerprint,
            onFrame);
        if (!_activeRelays.TryAdd(relayId, registration))
            return null;

        var valid = false;
        lock (_gate)
        {
            var descriptor = TryGetDescriptorLock(target.PluginId);
            var state = _approvals.StateLock(target.PluginId);
            valid = IsContributionsEnabledLock(target.WorkspaceRoot ?? _overlayWorkspaceRoot) &&
                    !_lifetime.IsCancellationRequested &&
                    descriptor is not null &&
                    IsPluginActiveLock(descriptor) &&
                    state is PluginApprovalState.Approved or PluginApprovalState.BuiltIn &&
                    string.Equals(_approvals.FingerprintLock(target.PluginId), target.Fingerprint, StringComparison.Ordinal) &&
                    PluginLifecycleLock(target.PluginId) == target.PluginLifecycleVersion &&
                    descriptor.FrontendActors.Any(candidate =>
                        string.Equals(candidate.Name, target.EndpointName, StringComparison.Ordinal) &&
                        string.Equals(candidate.Worker, target.WorkerExportName, StringComparison.Ordinal) &&
                        string.Equals(candidate.Actor, target.ActorExportName, StringComparison.Ordinal)) &&
                    ReferenceEquals(_connection.Socket, target.HostSocket) &&
                    target.HostSocket.State == WebSocketState.Open;
        }

        if (!valid)
        {
            registration.Dispose();
            return null;
        }

        return registration;
    }

    internal Task<bool> SendRelayFrameAsync(
        WebSocket hostSocket,
        ActorWireHeader header,
        ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken)
    {
        var frame = ActorWireProtocol.Encode(header, payload);
        return _connection.PushBinaryAsync(hostSocket, frame, cancellationToken);
    }

    private void HandleRelayBinaryFrame(ActorWireHeader header, byte[] payload)
    {
        if (header.RelayId is not { Length: > 0 } relayId) return;
        if (_activeRelays.TryGetValue(relayId, out var registration))
            registration.DeliverFrame(header, payload);
    }

    private void InvalidateRelaysForPlugin(string pluginId, string reason)
    {
        foreach (var entry in _activeRelays)
        {
            if (string.Equals(entry.Value.PluginId, pluginId, StringComparison.Ordinal))
                entry.Value.SignalRevoked(reason);
        }
        foreach (var entry in _activePageLeases)
        {
            if (string.Equals(entry.Value.PluginId, pluginId, StringComparison.Ordinal))
                entry.Value.SignalRevoked(reason);
        }
    }

    private void InvalidateRelaysForWorkspace(string workspaceRoot, string reason)
    {
        foreach (var entry in _activeRelays)
        {
            if (entry.Value.WorkspaceRoot is { } relayWorkspace &&
                Execution.WorkspacePaths.Equals(relayWorkspace, workspaceRoot))
                entry.Value.SignalRevoked(reason);
        }
        foreach (var entry in _activePageLeases)
        {
            if (entry.Value.WorkspaceRoot is { } leaseWorkspace &&
                Execution.WorkspacePaths.Equals(leaseWorkspace, workspaceRoot))
                entry.Value.SignalRevoked(reason);
        }
    }

    private void InvalidateRelaysForApprovalSnapshot(
        IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)> snapshot)
    {
        foreach (var entry in _activeRelays)
        {
            var registration = entry.Value;
            if (!snapshot.TryGetValue(registration.PluginId, out var current) ||
                current.State is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn) ||
                !string.Equals(current.Fingerprint, registration.Fingerprint, StringComparison.Ordinal))
            {
                registration.SignalRevoked("approval_revoked");
            }
        }
        foreach (var entry in _activePageLeases)
        {
            var lease = entry.Value;
            if (!snapshot.TryGetValue(lease.PluginId, out var current) ||
                current.State is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn) ||
                !string.Equals(current.Fingerprint, lease.Fingerprint, StringComparison.Ordinal))
            {
                lease.SignalRevoked("approval_revoked");
            }
        }
    }

    private void InvalidateAllRelays(string reason)
    {
        foreach (var entry in _activeRelays)
            entry.Value.SignalRevoked(reason);
        foreach (var entry in _activePageLeases)
            entry.Value.SignalRevoked(reason);
    }
}
