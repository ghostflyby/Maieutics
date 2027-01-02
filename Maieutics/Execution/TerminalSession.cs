using System.Text;
using Maieutics.Agent;
using Maieutics.Permissions;
using Maieutics.Processes;
using Microsoft.Extensions.Logging;
using XTerm;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Events;

namespace Maieutics.Execution;

/// <summary>Owns one PTY child, the headless terminal emulator, and the output pump that feeds it.</summary>
internal sealed class TerminalSession : IAsyncDisposable
{
    /// <summary>The maximum characters of row text kept on each side of the cursor for the content window.</summary>
    private const int CursorContextWindow = 6;

    private readonly TaskCompletionSource _disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly ITerminalProcessFactory _factory;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<TerminalSession> _logger;
    private readonly TerminalOptions _options;
    private readonly TimeProvider _screenClock;
    private readonly string _workingDirectory;
    private readonly TerminalSessionKind _kind;
    private readonly string _executable;
    private readonly IReadOnlyList<string> _launchArguments;
    private readonly EffectivePolicy _policy;
    private readonly ProcessExecution _execution;
    private readonly AgentSessionId? _ownerSessionId;
    private ProcessLaunchPlan.LaunchPlan? _launch;
    private readonly Lock _signalGate = new();
    private readonly Lock _viewGate = new();
    private readonly Lock _stateGate = new();
    private readonly Lock _terminalGate = new();
    private readonly Terminal _terminal;
    private readonly TerminalKeyEncoder _keyEncoder;
    private readonly TaskCompletionSource _exitCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _outputCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private bool _cursorBlink;
    private CursorStyle _cursorStyle = CursorStyle.Block;
    private int _columns;
    private int _rows;
    private int _disposeState;
    private int? _exitCode;
    private int? _terminationSignal;
    private long _baselineVersion;
    private long _lastChange;
    private bool _pumpFailed;
    private string?[]? _lastRowTexts;
    private TaskCompletionSource _screenChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _viewChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _screenVersion;
    private long _stateVersion;
    private ITerminalProcess? _process;
    private ProcessLaunchThread<ITerminalProcess>? _processStart;

    /// <summary>Ensures the child's exit is observed exactly once even though it can arrive
    /// through two paths: the reaper's <c>Exited</c> event and the post-spawn catch-up that
    /// replays an exit which fired before the handler was attached.</summary>
    private int _exitObserved;

    private Task? _pump;
    private CancellationTokenSource? _pumpLifetime;
    private TerminalSessionState _state = TerminalSessionState.Created;
    private TaskCompletionSource _stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TerminalSession(
        string sessionId,
        bool isDefault,
        string workingDirectory,
        TerminalSessionKind kind,
        string executable,
        IReadOnlyList<string> launchArguments,
        EffectivePolicy policy,
        TerminalOptions options,
        ITerminalProcessFactory factory,
        ILogger<TerminalSession> logger,
        ProcessExecution execution,
        ProcessLaunchPlan.LaunchPlan? launch = null,
        AgentSessionId? ownerSessionId = null,
        TimeProvider? screenClock = null)
    {
        SessionId = sessionId;
        IsDefault = isDefault;
        _workingDirectory = workingDirectory;
        _kind = kind;
        _executable = executable;
        _launchArguments = launchArguments;
        _policy = policy;
        _execution = execution;
        _ownerSessionId = ownerSessionId;
        _launch = launch;
        _options = options;
        _screenClock = screenClock ?? TimeProvider.System;
        _factory = factory;
        _logger = logger;
        _columns = options.Columns;
        _rows = options.Rows;
        _terminal = new Terminal(new XTerm.Options.TerminalOptions
        {
            Cols = _columns,
            Rows = _rows,
            Scrollback = ScrollbackLines
        });
        // The emulator has no cursor-style getter; it only raises CursorStyleChanged (DECSCUSR). The pump
        // raises it inside terminalGate while applying output, so the handlers need no further locking.
        _terminal.CursorStyleChanged += OnCursorStyleChanged;
        _keyEncoder = new TerminalKeyEncoder(_terminal);
    }

    private void OnCursorStyleChanged(
        object? sender,
        TerminalEvents.CursorStyleChangedEventArgs args)
    {
        _cursorStyle = args.Style;
        _cursorBlink = args.Blink;
    }

    internal const int ScrollbackLines = 200;

    internal string SessionId { get; }

    internal bool IsDefault { get; }

    internal TerminalSessionKind Kind => _kind;

    internal bool IsApprovedOutsideSandbox => _launch is { AllowsTerminalInput: false };

    internal string? SandboxRevision => Volatile.Read(ref _launch) switch
    {
        { Sandboxed: false } => SandboxSnapshot.Disabled.Revision,
        { } launch => launch.SandboxRevision,
        null => null
    };

    internal bool HasExited => _exitCompletion.Task.IsCompleted;

    /// <summary>The screen revision after output writes and resizes, independent of snapshot reads.</summary>
    internal long ScreenVersion => Volatile.Read(ref _screenVersion);

    /// <summary>The number of state transitions this session has published to view subscribers.
    /// Together with <see cref="ScreenVersion" /> it addresses the latest observable state of the
    /// session without sharing the model snapshot baseline.</summary>
    internal long StateVersion => Volatile.Read(ref _stateVersion);

    /// <summary>Captures a complete, bounded screen frame without touching the snapshot baseline
    /// the model tools diff against. A viewer redraws from this frame, so concurrent model
    /// snapshots and viewer frames never consume each other's changed rows.</summary>
    internal TerminalFrame CaptureViewFrame()
    {
        return CaptureFrame(TerminalSnapshotRequest.Viewer);
    }

    internal async Task WaitForOutputDrainAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _outputCompleted.Task.WaitAsync(_options.SettleTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Terminal {SessionId} reached the output drain deadline after child exit.", SessionId);
        }
    }

    /// <summary>Reads the most recent text that scrolled out of the active screen, in display order.</summary>
    internal string[] CaptureScrollback()
    {
        lock (_terminalGate)
        {
            var buffer = _terminal.Buffer;
            var remaining = _options.MaxSnapshotCharacters;
            var history = new List<string>();
            for (var row = buffer.YBase - 1; row >= 0 && remaining > 0; row--)
            {
                var line = buffer.GetLine(row);
                var text = line?.TranslateToString(trimRight: true) ?? string.Empty;
                if (text.Length > remaining) text = text[^remaining..];
                history.Add(text);
                remaining -= text.Length + 1;
            }
            history.Reverse();
            return history.ToArray();
        }
    }

    /// <summary>Waits until either the screen or the session state changes past the supplied
    /// versions. Signal-driven: the wait is re-armed under the same lock that publishes the
    /// change, so no update can be lost between the version check and the wait.</summary>
    internal async Task WaitForViewChangeAsync(
        long screenVersion,
        long stateVersion,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task signal;
            lock (_viewGate)
            {
                if (Volatile.Read(ref _screenVersion) != screenVersion ||
                    Volatile.Read(ref _stateVersion) != stateVersion)
                    return;

                signal = _viewChanged.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Resizes both the child's pseudo-terminal and the emulator to the given
    /// character-cell dimensions. The resize publishes a view-state change so an attached
    /// viewer redraws at the new size; a session that has not started keeps the size for its
    /// launch. The model snapshot baseline is dropped, so its next read is a complete frame.</summary>
    /// <returns><see langword="false" /> when the child's pseudo-terminal rejected the resize;
    /// the emulator keeps its previous size in that case.</returns>
    internal bool TryResize(int columns, int rows)
    {
        if (columns < 1 || rows < 1) return false;

        var process = Volatile.Read(ref _process);
        if (process is not null)
        {
            try
            {
                process.Resize(columns, rows);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or
                                               InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        lock (_terminalGate)
        {
            Volatile.Write(ref _columns, columns);
            Volatile.Write(ref _rows, rows);
            _terminal.Resize(columns, rows);
            _lastRowTexts = null;
            RecordScreenChangeLocked();
        }

        NotifyScreenChanged();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            await _disposalCompletion.Task.ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        try
        {
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            _launch?.ReleaseTemporaryDirectory();
            _lifetime.Dispose();
            _lifecycleGate.Dispose();
            _executionGate.Dispose();
        }

        if (failure is null)
            _disposalCompletion.TrySetResult();
        else
            _disposalCompletion.TrySetException(failure);

        await _disposalCompletion.Task.ConfigureAwait(false);
    }

    internal TerminalInfo GetSnapshot()
    {
        long version;
        bool alternateBuffer;
        lock (_terminalGate)
        {
            version = _screenVersion;
            alternateBuffer = _terminal.IsAlternateBufferActive;
        }

        lock (_stateGate)
        {
            return new TerminalInfo(SessionId, GetWireStateLocked(), ToWireKind(_kind), _exitCode,
                _executable, version, alternateBuffer);
        }
    }

    internal TerminalCloseResult GetCloseResult()
    {
        lock (_stateGate) return new TerminalCloseResult(GetWireStateLocked(), _exitCode, _terminationSignal);
    }

    private void EnsureLiveLocked()
    {
        if (_state == TerminalSessionState.Faulted) throw CreateFaultedException();
        if (_state == TerminalSessionState.Completed)
        {
            var reason = _exitCode is { } code ? $"with code {code}" : $"on signal {_terminationSignal}";
            throw new AgentToolException("terminal_session_completed",
                $"Terminal '{SessionId}' exited {reason}. Read its final screen with terminal_snapshot, " +
                "release it with terminal_close, then start a new session with terminal_run.");
        }

        ObjectDisposedException.ThrowIf(_state is TerminalSessionState.Closing or TerminalSessionState.Closed, this);
    }

    private ITerminalProcess BeginInput()
    {
        ITerminalProcess process;
        lock (_stateGate)
        {
            ThrowIfDisposed();
            EnsureLiveLocked();
            process = _process ?? throw CreateFaultedException();
            _state = TerminalSessionState.Busy;
            PublishStateLocked();
        }

        NotifyViewChanged();
        return process;
    }

    private void EndInput()
    {
        lock (_stateGate)
        {
            if (_state != TerminalSessionState.Busy) return;
            _state = TerminalSessionState.Idle;
            PublishStateLocked();
        }

        NotifyViewChanged();
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            lock (_stateGate)
            {
                EnsureLiveLocked();
                if (_state is TerminalSessionState.Idle or TerminalSessionState.Busy) return;
            }

            SetState(TerminalSessionState.Starting);
            try
            {
                // The default shell is a persistent, interactive launch: when the platform
                // has no native sandbox launcher it is reviewable and keeps terminal input
                // after approval instead of being hard-blocked.
                var launch = _launch ??= await _execution.PrepareAsync(
                    _policy, _executable, _launchArguments, _workingDirectory, "terminal_run",
                    "terminal_start_failed", _ownerSessionId, outsideSandbox: false,
                    reviewable: true, cancellationToken, hasTerminal: true,
                    allowTerminalInputAfterApproval: _kind == TerminalSessionKind.Persistent).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var processStart = StartProcess(launch, cancellationToken);
                _processStart = processStart;
                ITerminalProcess started;
                try
                {
                    started = await processStart.Ready
                        .WaitAsync(_options.StartupTimeout, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _launch = null;
                    _processStart = null;
                    _ = ReclaimLateSpawnAsync(processStart, launch, cancellationToken);
                    throw new AgentToolException(
                        "terminal_start_failed",
                        $"The terminal session '{SessionId}' exceeded its " +
                        $"{_options.StartupTimeout.TotalSeconds:0.###}s start budget.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller cancellation must surface as cancellation, not as a start failure
                    // (invariant 9); the not-yet-adopted spawn is reclaimed in case it lands late.
                    _launch = null;
                    _processStart = null;
                    _ = ReclaimLateSpawnAsync(processStart, launch, cancellationToken);
                    throw;
                }

                Volatile.Write(ref _process, started);
                lock (_terminalGate)
                {
                    _terminal.Reset();
                    _terminal.Resize(_columns, _rows);
                    _lastRowTexts = null;
                    _cursorStyle = CursorStyle.Block;
                    _cursorBlink = false;
                }

                // The reaper may have raised Exited before the in-task handler attach; the
                // published exit fields are the durable record, so replay that observation once.
                if (started.ExitCode is not null || started.TerminationSignal is not null)
                    OnProcessExited(started);

                StartPump(started);
                SetStateIdleIfStarting();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                SetState(TerminalSessionState.Faulted);
                throw;
            }
            catch (AgentToolException)
            {
                SetState(TerminalSessionState.Faulted);
                throw;
            }
            catch (Exception exception)
            {
                SetState(TerminalSessionState.Faulted);
                _logger.LogWarning(exception, "Could not start terminal session {SessionId}.", SessionId);
                throw new AgentToolException(
                    "terminal_start_failed",
                    $"The terminal session '{SessionId}' could not be started: {GetSafeMessage(exception)}");
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private ProcessLaunchThread<ITerminalProcess> StartProcess(
        ProcessLaunchPlan.LaunchPlan launch, CancellationToken cancellationToken)
    {
        var arguments = launch.Argv.Skip(1).ToArray();
        return ProcessLaunchThread<ITerminalProcess>.Start(() =>
        {
            var child = _factory.Start(
                launch.Argv[0], arguments, _workingDirectory, launch.Environment,
                Volatile.Read(ref _columns), Volatile.Read(ref _rows));
            child.GracefulExitTimeout = _options.GracefulExitTimeout;
            child.Exited += OnProcessExited;
            return child;
        }, launch.RequiresLiveLauncherThread, cancellationToken);
    }

    /// <summary>Disposes a spawn that completes after its start budget elapsed, so the late
    /// PTY child is reaped instead of leaking. A spawn that faults instead has no process to
    /// reclaim; the fault is observed here so it cannot vanish.</summary>
    private async Task ReclaimLateSpawnAsync(
        ProcessLaunchThread<ITerminalProcess> processStart,
        ProcessLaunchPlan.LaunchPlan launch,
        CancellationToken cancellationToken)
    {
        try
        {
            var late = await processStart.Ready.ConfigureAwait(false);
            await late.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancellationToken &&
                                                           cancellationToken.IsCancellationRequested)
        {
            // Cancellation won before the native spawn, so there is no child to reclaim.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not reclaim the late terminal spawn for {SessionId}.", SessionId);
        }
        finally
        {
            try
            {
                await processStart.JoinAsync().ConfigureAwait(false);
            }
            finally
            {
                launch.ReleaseTemporaryDirectory();
            }
        }
    }

    private void EnsureInputAllowed()
    {
        if (IsApprovedOutsideSandbox)
            throw new AgentToolException("terminal_input_denied",
                "A command approved to run outside the sandbox cannot receive terminal input.");
    }

    internal async Task<TerminalInputResult> ExecuteInputAsync(
        TerminalInputBatch batch,
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        EnsureInputAllowed();
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = BeginInput();
            var beforeWrite = ScreenVersion;
            var executedLines = 0;
            int? failedLine = null;
            try
            {
                foreach (var operation in batch.Operations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = EncodeOperationLocked(operation);
                    try
                    {
                        // The write links the session lifetime so a pty that stops draining its input queue
                        // cannot hold executionGate forever and block close/dispose; the pty write has no
                        // internal timeout and blocks for capacity.
                        using var write = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            _lifetime.Token);
                        // Earlier lines in the batch may already have echoed before the submit key.
                        beforeWrite = ScreenVersion;
                        await current.BaseStream.WriteAsync(bytes, write.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception) when (IsInputFailure(exception))
                    {
                        failedLine = operation.Line;
                        _logger.LogWarning(
                            exception,
                            "Terminal session {SessionId} rejected input on line {Line}.",
                            SessionId,
                            operation.Line);
                        break;
                    }

                    executedLines++;
                }
            }
            finally
            {
                EndInput();
            }

            var snapshot = await WaitForSnapshotAsync(snapshotRequest, beforeWrite, cancellationToken).ConfigureAwait(false);
            return new TerminalInputResult(
                executedLines,
                failedLine,
                snapshot.Settled,
                snapshot.Frame,
                snapshot.State,
                snapshot.ExitCode);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    internal async Task<TerminalPasteResult> PasteAsync(
        string text,
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureInputAllowed();
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ContainsForbiddenPasteControl(text))
                throw new AgentToolException(
                    "terminal_invalid_paste",
                    "Pasted text cannot contain an escape byte or control characters other than tab and newlines.");

            var current = BeginInput();
            bool bracketed;
            long beforeWrite;
            try
            {
                lock (_terminalGate)
                {
                    bracketed = _terminal.BracketedPasteMode;
                }

                var payload = bracketed ? "\x1b[200~" + text + "\x1b[201~" : text;
                var bytes = Encoding.UTF8.GetBytes(payload);
                // See ExecuteInputAsync: the write links the session lifetime so a child that stops
                // draining its input queue cannot hold executionGate forever and block close/dispose.
                using var write = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _lifetime.Token);
                beforeWrite = ScreenVersion;
                await current.BaseStream.WriteAsync(bytes, write.Token).ConfigureAwait(false);
            }
            finally
            {
                EndInput();
            }

            var snapshot = await WaitForSnapshotAsync(snapshotRequest, beforeWrite, cancellationToken).ConfigureAwait(false);
            return new TerminalPasteResult(
                bracketed,
                snapshot.Settled,
                snapshot.Frame,
                snapshot.State,
                snapshot.ExitCode);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    internal TerminalSnapshotResult Snapshot(TerminalSnapshotRequest snapshotRequest, long afterVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(snapshotRequest);
        ThrowIfDisposed();
        var frame = CaptureFrame(snapshotRequest);
        lock (_stateGate)
        {
            var quiet = HasExited
                ? _outputCompleted.Task.IsCompleted
                : frame.Version > afterVersion && _screenClock.GetElapsedTime(Volatile.Read(ref _lastChange)) >= QuietPeriod;
            var settled = quiet && frame.Version == ScreenVersion &&
                          _state is TerminalSessionState.Idle or TerminalSessionState.Completed;
            return new TerminalSnapshotResult(GetWireStateLocked(), _exitCode, settled, frame);
        }
    }

    /// <summary>Runs a one-shot command with a deadline. Returns <c>completed</c> with the exit code and final
    /// frame when the child exits in time, <c>running</c> with the session as a pollable handle on timeout, and
    /// throws OperationCanceledException (after terminating the child) when the caller cancels.</summary>
    internal async Task<TerminalRunResult> RunOnceAsync(
        TimeSpan timeout,
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (GetState() == TerminalSessionState.Faulted) throw CreateFaultedException();

                // The pump owns the pty reads; the pty library's own wait drains the stream with a sync read,
                // which races the pump's pending async read, so completion is event-driven via the reaper's
                // Exited signal instead.
                try
                {
                    await _exitCompletion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    var pending = Snapshot(snapshotRequest);
                    return new TerminalRunResult(SessionId, pending.State, pending.ExitCode, false, pending.Frame);
                }

                // The child is reaped. Let the pump drain the remaining output before capturing the final frame.
                await WaitForOutputDrainAsync(cancellationToken).ConfigureAwait(false);
                var final = Snapshot(snapshotRequest);
                return new TerminalRunResult(SessionId, final.State, final.ExitCode, final.Settled, final.Frame);
            }
            finally
            {
                _executionGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Start already adopted the child. Cancellation can land even before acquiring
            // the execution gate, so always stop the session before propagating it.
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Waits until the session's child process exits. Resolve-once semantics: the
    /// returned task completes even when the wait starts after the exit was observed. This is
    /// the completion signal behind the task plane's wait contract (ADR 0030 decision 5).</summary>
    internal Task WaitExitedAsync(CancellationToken cancellationToken)
    {
        return _exitCompletion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Waits until the output pump has applied at least <paramref name="minimum"/>
    /// screen writes. Signal-driven: the wait wakes on each screen-change notification and
    /// re-checks the version under the same lock that swaps the notification source, so no
    /// wakeup can be lost; a notification without a version bump (the child-exit path notifies
    /// without applying output) merely re-arms the wait.</summary>
    internal async Task WaitForScreenVersionAsync(long minimum, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task signal;
            lock (_signalGate)
            {
                if (Volatile.Read(ref _screenVersion) >= minimum) return;

                signal = _screenChanged.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<TerminalInterruptResult> InterruptAsync(
        TerminalSnapshotRequest snapshotRequest,
        CancellationToken cancellationToken)
    {
        if (IsApprovedOutsideSandbox)
        {
            // A PTY may be in raw mode. Close the one-shot without writing any input bytes.
            await CloseAsync(cancellationToken).ConfigureAwait(false);
            var closed = GetCloseResult();
            return new TerminalInterruptResult(true, CaptureFrame(snapshotRequest), closed.State, closed.ExitCode);
        }

        var batch = new TerminalInputBatch(
            [new TerminalKeysOperation(1, [new TerminalKey(null, new TerminalCharKey('c', TerminalKeyModifiers.Control))])],
            1);
        var result = await ExecuteInputAsync(batch, snapshotRequest, cancellationToken).ConfigureAwait(false);
        return new TerminalInterruptResult(
            result.Settled,
            result.Frame,
            result.State,
            result.ExitCode);
    }

    private async Task CloseAsync(CancellationToken cancellationToken)
    {
        await _lifetime.CancelAsync();
        await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (GetState() == TerminalSessionState.Closed) return;

                SetState(TerminalSessionState.Closing);
                await StopPumpAsync().ConfigureAwait(false);
                var current = _process;
                if (current is not null)
                    try
                    {
                        // Disposal runs the graceful ladder: graceful close, grace window, force kill, reaper wait.
                        await current.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(
                            exception,
                            "Could not dispose terminal session {SessionId} cleanly.",
                            SessionId);
                    }
                    finally
                    {
                        Volatile.Write(ref _process, null);
                    }

                if (_processStart is { } processStart)
                {
                    await processStart.JoinAsync().ConfigureAwait(false);
                    _processStart = null;
                }

                lock (_stateGate)
                {
                    _exitCode ??= current?.ExitCode;
                    _terminationSignal ??= current?.TerminationSignal;
                    _state = TerminalSessionState.Closed;
                    _exitCompletion.TrySetResult();
                    PublishStateLocked();
                }

                NotifyScreenChanged();
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        finally
        {
            _executionGate.Release();
        }
    }

    private void OnProcessExited(ITerminalProcess exited)
    {
        // Fired on the pty reaper thread; must not block. The reaper event — not stream EOF — is
        // the reliable child-exit signal: the pty read may stay open while a background job still
        // holds the terminal even though the shell itself exited.
        // Exits are ignored for any process the session did not adopt (a spawn that lost its
        // start budget races and is disposed unowned), and observed exactly once across the
        // event path and the post-spawn catch-up replay.
        if (!ReferenceEquals(exited, Volatile.Read(ref _process))) return;
        if (Interlocked.Exchange(ref _exitObserved, 1) != 0) return;
        _processStart?.ReleaseParent();

        bool closing;
        lock (_stateGate)
        {
            if (_state == TerminalSessionState.Closed) return;

            _exitCode = exited.ExitCode;
            _terminationSignal = exited.TerminationSignal;
            closing = _state == TerminalSessionState.Closing;
            if (!closing && !_pumpFailed) _state = TerminalSessionState.Completed;

            _exitCompletion.TrySetResult();
            PublishStateLocked();
        }

        if (!closing && exited.TerminationSignal is { } signal)
            _logger.LogWarning(
                "Terminal session {SessionId} child was terminated by signal {Signal}.",
                SessionId,
                signal);

        NotifyScreenChanged();
    }

    private byte[] EncodeOperationLocked(TerminalInputOperation operation)
    {
        // Key encoding reads terminal mode flags (application cursor keys, keypad) that the pump writes
        // under terminalGate; encode under the same lock so the byte sequence always reflects one screen state.
        lock (_terminalGate)
        {
            return operation switch
            {
                TerminalTextOperation text => Encoding.UTF8.GetBytes(text.Text),
                TerminalKeysOperation keys => _keyEncoder.Encode(keys.Keys),
                _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
            };
        }
    }

    private void StartPump(ITerminalProcess started)
    {
        _pumpLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _pump = PumpAsync(started, _pumpLifetime.Token);
    }

    private async Task PumpAsync(ITerminalProcess started, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[8_192];
            var chars = new char[8_192];
            var decoder = _utf8.GetDecoder();
            while (true)
            {
                var count = await started.BaseStream.ReadAsync(buffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0) break;

                lock (_terminalGate)
                {
                    var charCount = decoder.GetChars(buffer, 0, count, chars, 0);
                    var alternate = _terminal.IsAlternateBufferActive;
                    _terminal.Write(new string(chars, 0, charCount));
                    if (_terminal.IsAlternateBufferActive != alternate) _lastRowTexts = null;
                    RecordScreenChangeLocked();
                }

                NotifyScreenChanged();
            }

            // PTY EOF can race the reaper. Allow an ordinary exit to arrive before reporting a broken stream.
            if (_kind == TerminalSessionKind.Persistent && !HasExited && Volatile.Read(ref _disposeState) == 0)
            {
                try
                {
                    await _exitCompletion.Task.WaitAsync(_options.SettleTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    MarkFaulted(pumpFailed: false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            MarkFaulted(pumpFailed: true);
            _logger.LogWarning(exception, "Terminal session {SessionId} output pump failed.", SessionId);
        }
        finally
        {
            _outputCompleted.TrySetResult();
            NotifyScreenChanged();
        }
    }

    private TimeSpan QuietPeriod => TimeSpan.FromMilliseconds(Math.Min(80, _options.SettleTimeout.TotalMilliseconds / 3));

    private void RecordScreenChangeLocked()
    {
        Volatile.Write(ref _lastChange, _screenClock.GetTimestamp());
        Interlocked.Increment(ref _screenVersion);
    }

    /// <summary>Waits within one budget for a newer screen and a quiet interval. A silent
    /// startup returns an unsettled frame. Child exit wakes the wait to drain final output.</summary>
    internal async Task<TerminalSnapshotResult> WaitForSnapshotAsync(
        TerminalSnapshotRequest request, long afterVersion, CancellationToken cancellationToken)
    {
        var started = _screenClock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            lock (_signalGate) signal = _screenChanged.Task;

            var remaining = _options.SettleTimeout - _screenClock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) break;
            var wait = remaining;
            if (HasExited)
            {
                if (_outputCompleted.Task.IsCompleted) break;
            }
            else if (GetState() == TerminalSessionState.Faulted)
            {
                break;
            }
            else if (ScreenVersion > afterVersion)
            {
                var since = Math.Max(started, Volatile.Read(ref _lastChange));
                var quietRemaining = QuietPeriod - _screenClock.GetElapsedTime(since);
                if (quietRemaining <= TimeSpan.Zero) break;
                if (quietRemaining < wait) wait = quietRemaining;
            }

            try
            {
                await signal.WaitAsync(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), _screenClock, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Recheck the timestamp in case output raced the quiet timer.
            }
        }

        return Snapshot(request, afterVersion);
    }

    private void NotifyScreenChanged()
    {
        lock (_signalGate)
        {
            _screenChanged.TrySetResult();
            _screenChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        NotifyViewChanged();
    }

    /// <summary>Publishes one observable view change (screen or state) to subscribers. The
    /// signal source is replaced under its lock so a waiter that raced the publication either
    /// observed the new version or holds the fresh signal.</summary>
    private void NotifyViewChanged()
    {
        lock (_viewGate)
        {
            _viewChanged.TrySetResult();
            _viewChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private TerminalLaunchInfo? DescribeLaunch()
    {
        if (_launch is not { } launch) return null;
        var profile = launch.Profile;
        return new TerminalLaunchInfo(
            _workingDirectory, _options.MaxSessionsPerAgent, launch.Sandboxed,
            profile?.HostRead, profile?.NetworkAllowed,
            profile?.WritablePaths.Distinct(StringComparer.Ordinal).Take(12).ToArray(),
            profile is null ? null : _policy.For(PermissionKind.Write).DenyAll || profile.WriteDeniedPaths is { Count: > 0 },
            launch.TemporaryDirectory);
    }

    private TerminalFrame CaptureFrame(TerminalSnapshotRequest request)
    {
        var trackBaseline = request.TrackBaseline;
        var maximumCharacters = request.MaxCharacters ?? _options.MaxSnapshotCharacters;
        lock (_terminalGate)
        {
            var buffer = _terminal.Buffer;
            var columns = _terminal.Cols;
            var rows = _terminal.Rows;
            // A viewer frame is a complete redraw and owns no baseline: sharing the model
            // snapshot baseline would make the two consumers advance each other's diffs.
            var baseline = trackBaseline && request.Full is not true ? _lastRowTexts : null;
            var cursorVisible = buffer.Y >= buffer.YDisp && _terminal.CursorVisible;
            var cursorRow = cursorVisible ? buffer.Y - buffer.YDisp : (int?)null;
            var changedCount = 0;
            var characterCount = 0;
            var truncated = false;
            var omitted = 0;
            var currentRows = new string?[rows];
            for (var row = 0; row < rows; row++)
            {
                if (truncated && row != cursorRow) continue;
                var line = buffer.GetLine(buffer.YDisp + row);
                var text = line is null
                    ? string.Empty
                    : line.TranslateToString(trimRight: true, 0, Math.Min(columns, line.Length));

                if (truncated)
                {
                    // The budget is exhausted: only the cursor row is still delivered, truncated to the
                    // remaining budget (possibly empty), so the frame stays bounded and anchored.
                    var remaining = Math.Max(0, maximumCharacters - characterCount);
                    text = text[..Math.Min(text.Length, remaining)];
                }
                else if (characterCount + text.Length > maximumCharacters)
                {
                    truncated = true;
                    var remaining = Math.Max(0, maximumCharacters - characterCount);
                    text = text[..Math.Min(text.Length, remaining)];
                    omitted = EstimateOmittedCharacters(columns, row, rows);
                }

                currentRows[row] = text;
                characterCount += text.Length;
                if (baseline is not null && !string.Equals(text, baseline[row], StringComparison.Ordinal))
                    changedCount++;
            }

            // The cursor anchor alone does not count as a change. Round half a screen up for odd heights.
            var full = baseline is null || changedCount >= (rows + 1) / 2;
            var lines = new List<TerminalScreenRow>(full ? rows : changedCount + 1);
            for (var row = 0; row < rows; row++)
            {
                if (currentRows[row] is not { } text)
                {
                    // Only incremental frames inherit omitted rows from an earlier screen.
                    if (!full) currentRows[row] = baseline?[row];
                    continue;
                }

                if (full || row == cursorRow || !string.Equals(text, baseline?[row], StringComparison.Ordinal))
                    lines.Add(new TerminalScreenRow(row, text));
            }

            var version = _screenVersion;
            long? baseVersion = full ? null : _baselineVersion;
            if (trackBaseline)
            {
                _lastRowTexts = currentRows;
                _baselineVersion = version;
            }

            return new TerminalFrame(
                version,
                columns,
                rows,
                CaptureCursorLocked(buffer),
                _terminal.IsAlternateBufferActive,
                lines,
                full,
                truncated,
                omitted,
                baseVersion,
                _terminal.BracketedPasteMode,
                full && trackBaseline ? DescribeLaunch() : null);
        }
    }

    private TerminalCursor CaptureCursorLocked(TerminalBuffer buffer)
    {
        if (buffer.Y < buffer.YDisp || !_terminal.CursorVisible)
            return new TerminalCursor(0, 0, false, ToCursorStyleName(_cursorStyle), _cursorBlink, "", "", false);

        var row = buffer.Y - buffer.YDisp;
        var (left, right, unambiguous) = BuildCursorWindowLocked(buffer, row, buffer.X);
        return new TerminalCursor(row, buffer.X, true, ToCursorStyleName(_cursorStyle), _cursorBlink, left, right, unambiguous);
    }

    /// <summary>Builds the minimal left/right content window that uniquely locates the cursor gap within its row.
    /// Left and right grow together by total budget so the returned window is the shortest unambiguous reference;
    /// a row too repetitive to disambiguate falls back to the maximum windows with <c>Unambiguous=false</c>.</summary>
    private (string Left, string Right, bool Unambiguous) BuildCursorWindowLocked(
        TerminalBuffer buffer,
        int row,
        int column)
    {
        if (buffer.GetLine(buffer.YDisp + row) is not { } line) return ("", "", false);

        var contentLength = line.GetTrimmedLength();
        var rowText = line.TranslateToString(trimRight: true, 0, Math.Min(buffer.Cols, contentLength));
        var maxLeft = Math.Min(CursorContextWindow, column);
        var maxRight = Math.Min(
            CursorContextWindow,
            Math.Max(0, Math.Min(buffer.Cols, contentLength) - column));
        var atLineStart = column == 0;
        var atLineEnd = column >= contentLength;

        for (var budget = 1; budget <= maxLeft + maxRight; budget++)
            for (var leftLength = 0; leftLength <= Math.Min(budget, maxLeft); leftLength++)
            {
                var rightLength = budget - leftLength;
                if (rightLength < 0 || rightLength > maxRight) continue;

                // The window is the "L | R" gap: one side may be empty only when the cursor is at that
                // row edge. Otherwise a one-sided window makes an empty side ambiguous with a line end.
                if ((leftLength == 0 && rightLength == 0) ||
                    (leftLength == 0 && !atLineStart) ||
                    (rightLength == 0 && !atLineEnd))
                    continue;

                var left = ReadCells(line, column - leftLength, leftLength);
                var right = ReadCells(line, column, rightLength);
                if (CountBoundaryOccurrences(rowText, left, right) == 1)
                    return (left, right, true);
            }

        return (ReadCells(line, column - maxLeft, maxLeft), ReadCells(line, column, maxRight), false);
    }

    /// <summary>Reads <paramref name="count"/> cells starting at <paramref name="start"/>, keeping wide-character
    /// continuations (empty content cells) as part of the window.</summary>
    private static string ReadCells(BufferLine line, int start, int count)
    {
        var builder = new StringBuilder();
        for (var index = start; index < start + count; index++)
            builder.Append(line[index].Content);

        return builder.ToString();
    }

    /// <summary>Counts the row positions where <paramref name="left"/> ends exactly as <paramref name="right"/> begins.
    /// This is the boundary count, not the count of the concatenated window: for a periodic row such as
    /// <c>aaaaaaaaaa</c> the window may appear once while several internal gaps still match both sides.</summary>
    private static int CountBoundaryOccurrences(string text, string left, string right)
    {
        var count = 0;
        for (var boundary = 0; boundary <= text.Length; boundary++)
        {
            var leftOk = left.Length == 0 ||
                         (boundary >= left.Length &&
                          text.AsSpan(boundary - left.Length, left.Length).SequenceEqual(left));
            if (!leftOk) continue;

            var rightOk = right.Length == 0 ||
                          (boundary + right.Length <= text.Length &&
                           text.AsSpan(boundary, right.Length).SequenceEqual(right));
            if (rightOk) count++;
        }

        return count;
    }

    private static string ToCursorStyleName(CursorStyle style)
    {
        return style switch
        {
            CursorStyle.Bar => "bar",
            CursorStyle.Underline => "underline",
            _ => "block"
        };
    }

    private static int EstimateOmittedCharacters(int columns, int fromRow, int totalRows)
    {
        // The remaining visible rows each hold at most Columns characters; the budget already spent
        // is unknown here, so the estimate is the capacity of the rows the frame cut.
        return Math.Max(0, totalRows - fromRow - 1) * columns;
    }

    private async Task StopPumpAsync()
    {
        var cancellation = _pumpLifetime;
        var loop = _pump;
        _pumpLifetime = null;
        _pump = null;
        if (cancellation is null) return;

        await cancellation.CancelAsync();
        try
        {
            if (loop is not null) await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private TerminalSessionState GetState()
    {
        lock (_stateGate)
        {
            return _state;
        }
    }

    /// <summary>Internal test observability: completes on the next state transition, so a
    /// test can await a transition instead of polling <see cref="GetSnapshot"/>. A completed
    /// source is handed back once and a fresh one installed in the same locked section; a
    /// reader that races the transition therefore observes that edge instead of waiting for
    /// a second transition that may never happen.</summary>
    internal Task StateChanged
    {
        get
        {
            lock (_stateGate)
            {
                var changed = _stateChanged.Task;
                if (changed.IsCompleted)
                    _stateChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return changed;
            }
        }
    }

    private void SetState(TerminalSessionState value)
    {
        lock (_stateGate)
        {
            _state = value;
            PublishStateLocked();
        }

        NotifyViewChanged();
    }

    /// <summary>Advances the state version and wakes the test observation signal. The caller
    /// holds <see cref="_stateGate" /> and publishes the view change after releasing it.</summary>
    private void PublishStateLocked()
    {
        _stateVersion++;
        _stateChanged.TrySetResult();
    }

    /// <summary>Moves a starting session to idle without regressing a terminal state the
    /// reaper may have already recorded during startup.</summary>
    private void SetStateIdleIfStarting()
    {
        lock (_stateGate)
        {
            if (_state != TerminalSessionState.Starting) return;
            _state = TerminalSessionState.Idle;
            PublishStateLocked();
        }

        NotifyViewChanged();
    }

    private void MarkFaulted(bool pumpFailed)
    {
        lock (_stateGate)
        {
            if (_state is TerminalSessionState.Completed or TerminalSessionState.Closing or TerminalSessionState.Closed)
                return;
            _pumpFailed = pumpFailed;
            _state = TerminalSessionState.Faulted;
            PublishStateLocked();
        }

        NotifyViewChanged();
    }

    private AgentToolException CreateFaultedException()
    {
        return new AgentToolException(
            "terminal_faulted",
            $"The terminal session '{SessionId}' lost its PTY. Inspect terminal_snapshot, then use terminal_close and terminal_run.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
    }

    private static bool IsInputFailure(Exception exception)
    {
        return exception is IOException or ObjectDisposedException;
    }

    private static bool ContainsForbiddenPasteControl(string text)
    {
        foreach (var character in text)
            if (character == '\x1b' || (character < 0x20 && character is not ('\t' or '\n' or '\r')) || character == 0x7f)
                return true;

        return false;
    }

    private static string GetSafeMessage(Exception exception)
    {
        return exception switch
        {
            FileNotFoundException => "The configured shell executable was not found.",
            UnauthorizedAccessException => "The operating system denied access to the shell executable or workspace.",
            _ => "The terminal process could not be started."
        };
    }

    /// <summary>The wire state of the session. A one-shot command reports <c>running</c> while its child is
    /// alive (the internal idle state is an implementation detail); completed and terminal states pass through.</summary>
    private string GetWireStateLocked()
    {
        if (_kind == TerminalSessionKind.OneShot && _state == TerminalSessionState.Idle)
            return "running";

        return ToWireState(_state);
    }

    private static string ToWireState(TerminalSessionState value)
    {
        return value switch
        {
            TerminalSessionState.Created => "created",
            TerminalSessionState.Starting => "starting",
            TerminalSessionState.Idle => "idle",
            TerminalSessionState.Busy => "busy",
            TerminalSessionState.Completed => "completed",
            TerminalSessionState.Closing => "closing",
            TerminalSessionState.Closed => "closed",
            TerminalSessionState.Faulted => "faulted",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };
    }

    private static string ToWireKind(TerminalSessionKind value)
    {
        return value switch
        {
            TerminalSessionKind.Persistent => "persistent",
            TerminalSessionKind.OneShot => "oneshot",
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };
    }
}
