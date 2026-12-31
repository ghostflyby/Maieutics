using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.DenoExecution;

/// <summary>
///     The .NET side of the official Deno permission broker (<c>DENO_PERMISSION_BROKER_PATH</c>,
///     JSON-lines protocol, version 1; verified against Deno 2.9.5). When the env var is set, the
///     broker is the <b>single authority</b> for the child's permission checks: even launch-time
///     <c>--allow-*</c> flags do not short-circuit broker requests (verified: a child launched with
///     <c>--allow-env=PATH</c> still produced a broker request and the broker's deny won). Requests
///     arrive on a unix socket (peer-pid attributed like the control channel) or a Windows named
///     pipe; each request is resolved against the policy the owner registered for that process via
///     <see cref="RegisterPolicy"/> — exact allow → allow, exact deny → deny with the policy
///     reason, otherwise deny by default. The broker never prompts.
/// </summary>
internal sealed partial class DenoPermissionBroker : IAsyncDisposable
{
    private const int EnvelopeVersion = 1;
    private const int MaximumRequestLineBytes = 16 * 1024;
    private const int MaximumPendingConnections = 8;
    private const int ReadBufferBytes = 4 * 1024;
    private const int ProcPidVnodePathInfo = 9;
    private const int ProcVnodePathInfoSize = 2352;
    private const int ProcVnodeCurrentDirectoryPathOffset = 152;
    private const int ProcVnodePathLength = 1024;
    private static readonly TimeSpan PolicyRegistrationWait = TimeSpan.FromSeconds(10);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<DenoPermissionBroker> _logger;
    private readonly TimeSpan _policyRegistrationWait;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<EffectivePolicy>> _registrations = new();
    private readonly string? _socketPath;

    private readonly string? _pipeName;

    // Serializes the pipe listener's replacement (the accept loop) with its shutdown release (the
    // accept loop's cleanup), so a release can never race a replacement.
    private readonly Lock _listenerGate = new();
    private Task _loop = Task.CompletedTask;
    private Socket? _unixListener;

    // Internal as the disposal tests' seam: the pipe listener exists only in the Windows
    // branch, so the unix CI installs an equivalent stand-in to drive the same release path.
    internal NamedPipeServerStream? PipeListener;

    private DenoPermissionBroker(
        string? socketPath,
        string? pipeName,
        ILogger<DenoPermissionBroker> logger,
        TimeSpan policyRegistrationWait)
    {
        _socketPath = socketPath;
        _pipeName = pipeName;
        _logger = logger;
        _policyRegistrationWait = policyRegistrationWait;
    }

    /// <summary>Number of pid registration slots currently held. A request may create a pending
    /// slot before the owner registers; slots are released on registration, on
    /// <see cref="UnregisterProcess"/>, on the policy-arrival timeout in
    /// <see cref="GetPolicyAsync"/>, and on broker disposal. Exposed for tests to assert that a
    /// timed-out unknown pid leaves no slot behind.</summary>
    internal int RegistrationCount => _registrations.Count;

    /// <summary>Address REPL and plugin-host children use to reach the broker via
    /// <c>DENO_PERMISSION_BROKER_PATH</c>: a unix socket path on unix, the full named-pipe path
    /// (<c>\\.\pipe\name</c>) on Windows — Deno's broker client connects to the pipe by path, so
    /// the bare pipe name alone fails with <c>NotFound</c> (verified in CI).</summary>
    public string Address
    {
        get
        {
            // The listener is bound synchronously by Create before this is ever handed to a
            // child, so the address is unconditionally safe to spawn against.
            return _socketPath ?? (_pipeName is { } name ? $@"\\.\pipe\{name}" : string.Empty);
        }
    }

    /// <summary>Creates the broker with its listener already bound (unix socket or Windows named
    /// pipe). The accept loop runs in the background; the returned broker is ready to serve
    /// immediately, so no child can be spawned against a broker that is not yet listening.</summary>
    internal static DenoPermissionBroker Create(IRuntimeRootPath runtimeRoot, ILogger<DenoPermissionBroker> logger) =>
        Create(runtimeRoot, logger, PolicyRegistrationWait);

    /// <summary>Creates the broker like <see cref="Create(IRuntimeRootPath, ILogger{DenoPermissionBroker})"/>
    /// but with an overridden policy-arrival wait, so tests can exercise the timeout path (slot
    /// cleanup) without waiting the full production bound.</summary>
    internal static DenoPermissionBroker Create(
        IRuntimeRootPath runtimeRoot,
        ILogger<DenoPermissionBroker> logger,
        TimeSpan policyRegistrationWait)
    {
        ArgumentNullException.ThrowIfNull(runtimeRoot);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThan(policyRegistrationWait, TimeSpan.Zero);
        if (OperatingSystem.IsWindows())
        {
            var windowsBroker = new DenoPermissionBroker(
                null,
                $"maieutics-broker-{Guid.NewGuid():N}",
                logger,
                policyRegistrationWait);
            windowsBroker.PipeListener = new NamedPipeServerStream(
                windowsBroker._pipeName!,
                PipeDirection.InOut,
                MaximumPendingConnections,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            windowsBroker._loop = windowsBroker.AcceptLoopAsync();
            return windowsBroker;
        }

        var socketPath = ApplicationPaths.CreateUnixSocketPath(runtimeRoot, "b");
        var broker = new DenoPermissionBroker(socketPath, null, logger, policyRegistrationWait);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(MaximumPendingConnections);
        broker._unixListener = listener;
        broker._loop = broker.AcceptLoopAsync();
        return broker;
    }

    /// <summary>Completes the registration slot with the effective policy for one child, captured
    /// once at launch (AGENTS.md invariant 19: the policy never changes mid-operation). A request
    /// that arrives before registration waits on the slot (see <see cref="GetPolicyAsync"/>), so
    /// there is no spawn-to-register window.
    ///     <para>
    ///     A slot that is already completed belongs to a child that has exited: its owner retires
    ///     it through <see cref="UnregisterProcess"/> when the child's completion is observed, but
    ///     a registration can still arrive for a recycled pid — the OS may reuse the id before the
    ///     exit was observed. A pid identifies exactly one live process, so the new policy replaces
    ///     the dead child's slot rather than silently completing an already-completed source (which
    ///     would leave the new child evaluated against the old child's policy).
    ///     </para></summary>
    internal void RegisterPolicy(int processId, EffectivePolicy policy)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        ArgumentNullException.ThrowIfNull(policy);
        var slot = _registrations.GetOrAdd(
            processId,
            static _ => new TaskCompletionSource<EffectivePolicy>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (slot.TrySetResult(policy)) return;

        // The existing slot is already settled (a dead child's policy, or a cancellation from
        // the arrival timeout). Replace it, but only if the stale entry is still the one mapped
        // to this pid: TryUpdate compares by reference, so a concurrent replacement wins and this
        // registration re-runs against the winner instead of clobbering a live sibling's slot.
        var fresh = new TaskCompletionSource<EffectivePolicy>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_registrations.TryUpdate(processId, fresh, slot))
        {
            fresh.TrySetResult(policy);
            return;
        }

        RegisterPolicy(processId, policy);
    }

    internal void UnregisterProcess(int processId)
    {
        if (!_registrations.TryRemove(processId, out var slot)) return;

        slot.TrySetCanceled();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected at shutdown.
        }

        if (_socketPath is not null)
            try
            {
                File.Delete(_socketPath);
            }
            catch
            {
                // Best-effort socket cleanup must not mask shutdown.
            }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    try
                    {
                        await PipeListener!.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    _ = ServePipeConnectionAsync(PipeListener, _lifetime.Token);
                    lock (_listenerGate)
                    {
                        PipeListener = new NamedPipeServerStream(
                            _pipeName!,
                            PipeDirection.InOut,
                            MaximumPendingConnections,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);
                    }
                }

                return;
            }

            var listener = _unixListener;
            if (listener is null) return;
            while (!_lifetime.IsCancellationRequested)
            {
                var connection = await listener.AcceptAsync(_lifetime.Token).ConfigureAwait(false);
                _ = ServeSocketConnectionAsync(connection, _lifetime.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _unixListener?.Dispose();

            // The unix cleanup cannot release the Windows named-pipe listener: this loop creates
            // and replaces it, and DisposeAsync only awaits this loop. Swap it out under the same
            // lock the replacement takes so a release never races a replacement, then dispose the
            // captured instance so shutdown cannot leave the pipe handle open.
            NamedPipeServerStream? pipe;
            lock (_listenerGate)
            {
                pipe = PipeListener;
                PipeListener = null;
            }

            pipe?.Dispose();
        }
    }

    /// <summary>Waits (signal-driven, bounded) for the effective policy registered for a process.
    /// A request may arrive before the owner registers (the child connects immediately after
    /// spawn), so an unknown pid gets a pending slot and waits for the policy instead of being
    /// denied by default; if the policy never arrives within the bound, the caller denies by
    /// default.</summary>
    private async Task<EffectivePolicy> GetPolicyAsync(int processId, CancellationToken cancellationToken)
    {
        var slot = _registrations.GetOrAdd(
            processId,
            static _ => new TaskCompletionSource<EffectivePolicy>(TaskCreationOptions.RunContinuationsAsynchronously));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_policyRegistrationWait);
        try
        {
            return await slot.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The policy may have arrived exactly as the wait timed out; prefer a concurrent
            // registration over the default deny.
            if (slot.Task.IsCompletedSuccessfully)
                return slot.Task.Result;

            _logger.LogDebug(
                "Permission broker policy for process {ProcessId} did not arrive within {Wait}; denying by default.",
                processId,
                _policyRegistrationWait);
            // The owner never registered the policy, so no UnregisterProcess will clean this pid
            // up (that only runs on a reported exit). Remove the pending slot to avoid a permanent
            // leak for an unknown pid. The removal is safe under concurrency: TryRemove returns the
            // winning slot, and a concurrent RegisterPolicy that just completed it is observed
            // through the slot's task — TrySetCanceled is a no-op on an already-completed task.
            if (_registrations.TryRemove(processId, out var removed))
                removed.TrySetCanceled();
            return EffectivePolicy.Default;
        }
    }

    private async Task ServeSocketConnectionAsync(Socket connection, CancellationToken cancellationToken)
    {
        try
        {
            if (!PeerProcessCredentials.TryGetPeerIdentity(connection, out var processId, out _) ||
                processId <= 0)
            {
                _logger.LogWarning("Rejected permission broker connection with an unexpected peer identity.");
                return;
            }

            var policy = await GetPolicyAsync(processId, cancellationToken).ConfigureAwait(false);
            await using var stream = new NetworkStream(connection, ownsSocket: false);
            await ServeConnectionAsync(stream, processId, policy, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
        {
            _logger.LogDebug(exception, "Permission broker connection ended before EOF.");
        }
        finally
        {
            connection.Dispose();
        }
    }

    private async Task ServePipeConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            var processId = GetClientProcessId(pipe);
            if (processId <= 0)
            {
                _logger.LogWarning("Rejected permission broker named-pipe connection with an unexpected peer identity.");
                return;
            }

            var policy = await GetPolicyAsync(processId, cancellationToken).ConfigureAwait(false);
            await ServeConnectionAsync(pipe, processId, policy, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            _logger.LogDebug(exception, "Permission broker named-pipe connection ended before EOF.");
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static int GetClientProcessId(NamedPipeServerStream pipe)
    {
        var handle = pipe.SafePipeHandle.DangerousGetHandle();
        return GetNamedPipeClientProcessId(handle, out var processId) ? unchecked((int)processId) : 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipeHandle, out uint clientProcessId);

    private async Task ServeConnectionAsync(
        Stream stream,
        int processId,
        EffectivePolicy policy,
        CancellationToken cancellationToken)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaximumRequestLineBytes + 1);
        var replyBuffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        try
        {
            var count = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count,
                    Math.Min(ReadBufferBytes, MaximumRequestLineBytes + 1 - count)), cancellationToken).ConfigureAwait(false);
                if (read == 0) return;
                count += read;
                var start = 0;
                while (Array.IndexOf(buffer, (byte)'\n', start, count - start) is var end && end >= 0)
                {
                    await HandleRequestAsync(stream, buffer.AsMemory(start, end - start), replyBuffer,
                        processId, policy, cancellationToken).ConfigureAwait(false);
                    start = end + 1;
                }
                count -= start;
                if (count > MaximumRequestLineBytes) return;
                if (start > 0) buffer.AsSpan(start, count).CopyTo(buffer);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async Task HandleRequestAsync(
        Stream stream,
        ReadOnlyMemory<byte> line,
        System.Buffers.ArrayBufferWriter<byte> replyBuffer,
        int processId,
        EffectivePolicy policy,
        CancellationToken cancellationToken)
    {
        if (line.Length == 0) return;

        DenoBrokerRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(line.Span, DenoBrokerJsonContext.Default.DenoBrokerRequest);
        }
        catch (JsonException)
        {
            _logger.LogDebug("Ignored a malformed permission broker request.");
            return;
        }

        if (request is null ||
            request.Version != EnvelopeVersion ||
            request.Id is null ||
            string.IsNullOrWhiteSpace(request.Permission))
            return;

        var value = request.Value ?? string.Empty;
        var liveWorkingDirectory = DenoPermissionResolver.NeedsWorkingDirectory(request.Permission, value)
            ? TryReadProcessWorkingDirectory(processId)
            : null;
        var decision = DenoPermissionResolver.Resolve(policy, request.Permission, value, liveWorkingDirectory);
        var response = DenoBrokerResponse.ForDecision(request.Id.Value, decision);
        replyBuffer.ResetWrittenCount();
        using (var writer = new Utf8JsonWriter(replyBuffer))
            JsonSerializer.Serialize(writer, response, DenoBrokerJsonContext.Default.DenoBrokerResponse);
        replyBuffer.GetSpan(1)[0] = (byte)'\n';
        replyBuffer.Advance(1);
        await stream.WriteAsync(replyBuffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogDebug(
            "Permission broker {Decision} {Permission} {Value} for process.",
            decision.IsAllowed ? "allowed" : "denied",
            request.Permission,
            request.Value);
    }

    /// <summary>Reads the peer process's live OS working directory when resolving a relative
    /// path request, so <c>Deno.chdir</c> cannot make the broker judge a relative path against
    /// a stale startup directory. Returns null on Windows or on lookup failure, where the
    /// resolver falls back to the policy's registered working directory.</summary>
    private static string? TryReadProcessWorkingDirectory(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var target = File.ResolveLinkTarget($"/proc/{processId}/cwd", returnFinalTarget: true);
                return target is null ? null : Path.TrimEndingDirectorySeparator(target.FullName);
            }

            if (OperatingSystem.IsMacOS())
            {
                var buffer = new byte[ProcVnodePathInfoSize];
                var result = ProcPidInfo(processId, ProcPidVnodePathInfo, 0, buffer, buffer.Length);
                if (result != ProcVnodePathInfoSize) return null;
                var pathSpan = buffer.AsSpan(ProcVnodeCurrentDirectoryPathOffset, ProcVnodePathLength);
                var terminator = pathSpan.IndexOf((byte)0);
                if (terminator <= 0) return null;
                return Path.TrimEndingDirectorySeparator(Encoding.UTF8.GetString(pathSpan[..terminator]));
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    [LibraryImport("libproc", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static partial int ProcPidInfo(
        int pid,
        int flavor,
        ulong arg,
        [Out] byte[] buffer,
        int bufferSize);
}
