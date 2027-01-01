using Maieutics.Agent;
using Maieutics.Permissions;
using Maieutics.Processes;
using Microsoft.Extensions.Logging;

namespace Maieutics.Execution;

/// <summary>Owns the terminal sessions of every Agent session. Sessions survive across turns and die with
/// their Agent session or the process. Each session captures the effective policy of its owning Agent
/// session at reserve time (ADR 0018 §7); the policy never changes mid-operation.</summary>
internal sealed class TerminalRegistry(
    SessionWorkspaceRouter workspaces,
    TerminalOptions options,
    ITerminalProcessFactory factory,
    ILogger<TerminalSession> logger,
    PermissionPolicyAcquirer acquirer,
    ProcessExecution execution) : IAsyncDisposable
{
    private const string DefaultSessionId = "default";

    private readonly TaskCompletionSource _disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, Dictionary<string, TerminalSession>> _sessions = [];
    private int _disposeState;

    internal string[] TerminalsWithDifferentSandbox(AgentSessionId owner, string revision)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(owner, out var sessions)) return [];
            return sessions.Values
                .Where(session => !session.HasExited && session.SandboxRevision is { } prior && prior != revision)
                .Select(static session => session.SessionId)
                .Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal Task ReleaseAsync(AgentSessionId owner, bool deleted)
    {
        TerminalSession[] snapshot;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(owner, out var owned)) return Task.CompletedTask;
            snapshot = [.. owned.Values.Where(session => deleted || session.HasExited)];
            foreach (var session in snapshot) owned.Remove(session.SessionId);
            if (owned.Count == 0) _sessions.Remove(owner);
        }
        return Task.WhenAll(snapshot.Select(static session => session.DisposeAsync().AsTask()));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            await _disposalCompletion.Task.ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        TerminalSession[] snapshot;
        lock (_gate)
        {
            snapshot = _sessions.Values.SelectMany(static value => value.Values).ToArray();
            _sessions.Clear();
        }

        try
        {
            await Task.WhenAll(snapshot.Select(static session => session.DisposeAsync().AsTask()))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is null)
            _disposalCompletion.TrySetResult();
        else
            _disposalCompletion.TrySetException(failure);

        await _disposalCompletion.Task.ConfigureAwait(false);
    }

    internal async Task<TerminalRunResult> RunOnceAsync(
        AgentSessionId ownerSessionId,
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout,
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken,
        bool outsideSandbox = false,
        AgentToolContext? run = null)
    {
        var kind = timeout.HasValue ? TerminalSessionKind.OneShot : TerminalSessionKind.Persistent;
        var workspaceSnapshot = workspaces.Resolve(ownerSessionId).Capture();
        var workingDirectory = workspaceSnapshot.RootPath;
        var policy = acquirer.Acquire(WorkspacePermissionSurface.ProcessBaseline(workspaceSnapshot, acquirer.Preset), ownerSessionId);
        // Authorization may suspend for user input. Resolve it before reserving a live PTY.
        var launch = await execution.PrepareAsync(policy, executable, arguments, workingDirectory,
            "terminal_run", "terminal_start_failed", ownerSessionId, outsideSandbox,
            // Every terminal launch is reviewable. A platform without a native sandbox
            // launcher (Windows today) would otherwise hard-block persistent shells; the
            // approval binds the exact command, working directory and interaction mode.
            reviewable: true, cancellationToken, hasTerminal: true, run: run,
            allowTerminalInputAfterApproval: kind == TerminalSessionKind.Persistent).ConfigureAwait(false);
        TerminalSession session;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session = Reserve(ownerSessionId, Guid.NewGuid().ToString("N"), false, kind, executable,
                arguments, workingDirectory, policy, launch);
        }
        catch
        {
            launch.ReleaseTemporaryDirectory();
            throw;
        }
        if (timeout is { } deadline)
        {
            TerminalRunResult result;
            try
            {
                result = await session.RunOnceAsync(deadline, snapshotRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A cancelled or failed one-shot is dead (its child was already terminated on the
                // cancellation path): release the slot and dispose outside the registry lock.
                await RemoveAndDisposeAsync(ownerSessionId, session).ConfigureAwait(false);
                throw;
            }

            // Retain the handle if the child or its output stream outlives the wait.
            if (result is { State: "completed", Settled: true })
            {
                await RemoveAndDisposeAsync(ownerSessionId, session).ConfigureAwait(false);
            }
            else
            {
                result = result with
                {
                    TaskUri = TerminalTaskResourceSource.ComposeUri(ownerSessionId, session.SessionId)
                };
            }

            return result;
        }

        try
        {
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = await session.WaitForSnapshotAsync(snapshotRequest, 0, cancellationToken).ConfigureAwait(false);
            return new TerminalRunResult(session.SessionId, snapshot.State, snapshot.ExitCode,
                snapshot.Settled, snapshot.Frame);
        }
        catch
        {
            await RemoveAndDisposeAsync(ownerSessionId, session).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Lists every Agent session's timed-out one-shots as task-resource handles
    /// (ADR 0028): these stay readable at their task URI until closed.</summary>
    internal TerminalTaskHandle[] ListOneShotTasks()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _sessions
                .SelectMany(static owned => owned.Value.Values.Select(session => (owned.Key, Session: session)))
                .Where(static entry => entry.Session.Kind == TerminalSessionKind.OneShot)
                .Select(static entry => ToTaskHandle(entry.Key, entry.Session))
                .ToArray();
        }
    }

    /// <summary>Reads one one-shot's live state for its task snapshot (ADR 0028); null when
    /// the ids name no registered one-shot.</summary>
    internal TerminalTaskHandle? TryGetOneShotTask(AgentSessionId ownerSessionId, string sessionId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_sessions.TryGetValue(ownerSessionId, out var owned) &&
                owned.TryGetValue(sessionId, out var session) &&
                session.Kind == TerminalSessionKind.OneShot)
                return ToTaskHandle(ownerSessionId, session);

            return null;
        }
    }

    /// <summary>Waits until one one-shot's child process exits and returns its settled task
    /// handle — the wait half of the task plane's control contract (ADR 0030 decision 5).
    /// Waiting on an already-exited one-shot returns immediately; on a removed one-shot this
    /// fails the caller with the registry's typed miss.</summary>
    /// <exception cref="ArgumentException">No registered one-shot matches the ids.</exception>
    /// <exception cref="TimeoutException">The child stayed alive past the timeout.</exception>
    internal async Task<TerminalTaskHandle> WaitOneShotAsync(
        AgentSessionId ownerSessionId,
        string sessionId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var session = GetRegisteredOneShot(ownerSessionId, sessionId);
        // The bounded wait layers a timeout over the session's exit signal; the underlying
        // wait outlives a timeout on CancellationToken.None and settles at the process's real
        // exit (or the close path), so no cancellation side state is left behind.
        await session.WaitExitedAsync(CancellationToken.None).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

        return TryGetOneShotTask(ownerSessionId, sessionId) ??
               throw new ArgumentException(
                   $"No registered one-shot terminal session matches '{sessionId}'.",
                   nameof(sessionId));
    }

    /// <summary>Cancels one one-shot by closing its session and returns the terminal task
    /// handle — the cancel half of the task plane's control contract (ADR 0030 decision 5).
    /// An already-terminal one-shot returns unchanged, so the operation is idempotent; the
    /// close removes a live one-shot from the registry, matching terminal_close semantics.</summary>
    /// <exception cref="ArgumentException">No registered one-shot matches the ids.</exception>
    internal async Task<TerminalTaskHandle> CancelOneShotAsync(
        AgentSessionId ownerSessionId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var handle = TryGetOneShotTask(ownerSessionId, sessionId) ??
                     throw new ArgumentException(
                         $"No registered one-shot terminal session matches '{sessionId}'.",
                         nameof(sessionId));
        if (TerminalTaskResourceSource.MapStatus(handle) != "working")
            return handle;

        await CloseAsync(ownerSessionId, sessionId, cancellationToken).ConfigureAwait(false);
        return handle with { State = "closed" };
    }

    private TerminalSession GetRegisteredOneShot(AgentSessionId ownerSessionId, string sessionId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_sessions.TryGetValue(ownerSessionId, out var owned) &&
                owned.TryGetValue(sessionId, out var session) &&
                session.Kind == TerminalSessionKind.OneShot)
                return session;
        }

        throw new ArgumentException(
            $"No registered one-shot terminal session matches '{sessionId}'.",
            nameof(sessionId));
    }

    private static TerminalTaskHandle ToTaskHandle(AgentSessionId ownerSessionId, TerminalSession session)
    {
        var snapshot = session.GetSnapshot();
        return new TerminalTaskHandle(ownerSessionId, snapshot.SessionId, snapshot.State, snapshot.ExitCode);
    }

    internal TerminalInfo[] List(AgentSessionId ownerSessionId)
    {
        TerminalSession[] snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_sessions.TryGetValue(ownerSessionId, out var owned)) return [];
            snapshot = owned.Values.ToArray();
        }

        return snapshot
            .OrderByDescending(static session => session.IsDefault)
            .ThenBy(static session => session.SessionId, StringComparer.Ordinal)
            .Select(static session => session.GetSnapshot())
            .ToArray();
    }

    /// <summary>Finds one session-owned terminal for a live view; null when the ids name no
    /// registered session. The owner id is the authorization anchor: a terminal id belonging
    /// to another Agent session is indistinguishable from a missing one.</summary>
    internal TerminalSession? Find(AgentSessionId ownerSessionId, string sessionId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _sessions.TryGetValue(ownerSessionId, out var owned) &&
                   owned.TryGetValue(sessionId, out var session)
                ? session
                : null;
        }
    }

    /// <summary>Writes viewer input to one explicitly addressed session. The text is written
    /// as UTF-8 without escape processing; control keys travel the same path the model's
    /// terminal tools use, so the child's own line discipline handles them.</summary>
    internal async Task<TerminalInputResult> WriteAsync(
        AgentSessionId ownerSessionId,
        string sessionId,
        string text,
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var session = GetExisting(ownerSessionId, sessionId);
        var batch = new TerminalInputBatch([new TerminalTextOperation(1, text)], 1);
        return await session.ExecuteInputAsync(batch, snapshotRequest, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resizes one session-owned terminal. The owner id is the authorization anchor,
    /// so a terminal id of another Agent session is indistinguishable from a missing one.</summary>
    internal bool Resize(AgentSessionId ownerSessionId, string sessionId, int columns, int rows)
    {
        return GetExisting(ownerSessionId, sessionId).TryResize(columns, rows);
    }

    internal async Task<TerminalInputResult> ExecuteAsync(
        AgentSessionId ownerSessionId,
        TerminalInputBatch batch,
        TerminalSnapshotRequest snapshotRequest,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var session = GetOrReserveDefault(ownerSessionId, sessionId);
        return await session.ExecuteInputAsync(batch, snapshotRequest, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<TerminalPasteResult> PasteAsync(
        AgentSessionId ownerSessionId,
        string text,
        TerminalSnapshotRequest snapshotRequest,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var session = GetOrReserveDefault(ownerSessionId, sessionId);
        return await session.PasteAsync(text, snapshotRequest, cancellationToken).ConfigureAwait(false);
    }

    internal TerminalSnapshotResult Snapshot(
        AgentSessionId ownerSessionId,
        TerminalSnapshotRequest snapshotRequest,
        string? sessionId)
    {
        // A read never starts the shell: only a write (execute, paste) lazily creates the default session.
        var session = GetExisting(ownerSessionId, ResolveSessionId(sessionId));
        return session.Snapshot(snapshotRequest);
    }

    internal Task<TerminalSnapshotResult> WaitForSnapshotAsync(
        AgentSessionId ownerSessionId, TerminalSnapshotRequest request, string? sessionId,
        long afterVersion, CancellationToken cancellationToken) =>
        GetExisting(ownerSessionId, ResolveSessionId(sessionId))
            .WaitForSnapshotAsync(request, afterVersion, cancellationToken);

    internal async Task<TerminalInterruptResult> InterruptAsync(
        AgentSessionId ownerSessionId,
        TerminalSnapshotRequest snapshotRequest,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        // A control call never starts the shell: only a write (execute, paste) lazily creates the default session.
        var session = GetExisting(ownerSessionId, ResolveSessionId(sessionId));
        var result = await session.InterruptAsync(snapshotRequest, cancellationToken).ConfigureAwait(false);
        if (session.IsApprovedOutsideSandbox)
            await RemoveAndDisposeAsync(ownerSessionId, session).ConfigureAwait(false);
        return result;
    }

    internal async Task<TerminalCloseResult> CloseAsync(
        AgentSessionId ownerSessionId,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var resolvedSessionId = ResolveSessionId(sessionId);
        var session = GetExisting(ownerSessionId, resolvedSessionId);

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not close terminal session {SessionId} cleanly.", resolvedSessionId);
            throw new AgentToolException(
                "terminal_close_failed",
                $"The terminal session '{resolvedSessionId}' could not be closed cleanly.");
        }
        finally
        {
            Remove(ownerSessionId, resolvedSessionId, session);
        }

        return session.GetCloseResult();
    }

    /// <summary>Releases a failed or finished session. Removes its slot under the lock
    /// and disposes it outside the lock.</summary>
    private async Task RemoveAndDisposeAsync(AgentSessionId ownerSessionId, TerminalSession session)
    {
        Remove(ownerSessionId, session.SessionId, session);
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not dispose terminal session {SessionId}.",
                session.SessionId);
        }
    }

    private TerminalSession GetOrReserveDefault(AgentSessionId ownerSessionId, string? sessionId)
    {
        var resolvedSessionId = ResolveSessionId(sessionId);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_sessions.TryGetValue(ownerSessionId, out var owned) &&
                owned.TryGetValue(resolvedSessionId, out var existing))
                return existing;

            if (!string.Equals(resolvedSessionId, DefaultSessionId, StringComparison.Ordinal))
                throw NotFound(resolvedSessionId);
        }

        var snapshot = workspaces.Resolve(ownerSessionId).Capture();
        var workingDirectory = snapshot.RootPath;
        var policy = acquirer.Acquire(WorkspacePermissionSurface.ProcessBaseline(snapshot, acquirer.Preset), ownerSessionId);
        return Reserve(ownerSessionId, DefaultSessionId, true, TerminalSessionKind.Persistent, options.Shell,
            options.Arguments, workingDirectory, policy);
    }

    private TerminalSession Reserve(
        AgentSessionId ownerSessionId,
        string sessionId,
        bool isDefault,
        TerminalSessionKind kind,
        string executable,
        IReadOnlyList<string> launchArguments,
        string workingDirectory,
        EffectivePolicy policy,
        ProcessLaunchPlan.LaunchPlan? launch = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_sessions.TryGetValue(ownerSessionId, out var owned))
            {
                owned = new Dictionary<string, TerminalSession>(StringComparer.Ordinal);
                _sessions.Add(ownerSessionId, owned);
            }

            if (owned.TryGetValue(sessionId, out var existing)) return existing;

            if (owned.Count >= options.MaxSessionsPerAgent)
                throw new AgentToolException(
                    "terminal_session_limit",
                    $"An Agent session may own at most {options.MaxSessionsPerAgent} terminal sessions. " +
                    "Use terminal_list and release unused sessions with terminal_close.");

            var created = new TerminalSession(
                sessionId,
                isDefault,
                workingDirectory,
                kind,
                executable,
                launchArguments,
                policy,
                options,
                factory,
                logger,
                execution,
                launch,
                ownerSessionId);
            owned.Add(sessionId, created);
            return created;
        }
    }

    private TerminalSession GetExisting(AgentSessionId ownerSessionId, string sessionId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_sessions.TryGetValue(ownerSessionId, out var owned) &&
                owned.TryGetValue(sessionId, out var session))
                return session;
        }

        throw NotFound(sessionId);
    }

    private void Remove(AgentSessionId ownerSessionId, string sessionId, TerminalSession expected)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(ownerSessionId, out var owned) ||
                !owned.TryGetValue(sessionId, out var current) ||
                !ReferenceEquals(current, expected))
                return;

            owned.Remove(sessionId);
            if (owned.Count == 0) _sessions.Remove(ownerSessionId);
        }
    }

    private static string ResolveSessionId(string? sessionId)
    {
        if (sessionId is null) return DefaultSessionId;

        if (string.IsNullOrWhiteSpace(sessionId))
            throw new AgentToolException("terminal_invalid_arguments", "sessionId cannot be empty.");

        return sessionId;
    }

    private static AgentToolException NotFound(string sessionId)
    {
        return new AgentToolException(
            "terminal_session_not_found",
            $"The terminal session '{sessionId}' does not exist.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
    }
}
