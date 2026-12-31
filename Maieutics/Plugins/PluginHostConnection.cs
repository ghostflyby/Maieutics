using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed class PluginHostConnection(ILogger logger)
{
    private readonly Lock _gate = new();
    private WebSocket? _socket;
    internal WebSocket? Socket
    {
        get { lock (_gate) return _outbound is null ? null : _socket; }
    }

    internal async Task WaitForDetachAsync(CancellationToken shutdownBudget)
    {
        Task released;
        lock (_gate) released = _socket is null ? Task.CompletedTask : _hostConnectionReleased.Task;
        try
        {
            await released.WaitAsync(shutdownBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownBudget.IsCancellationRequested)
        {
            logger.LogWarning("The plugin host connection did not detach within the shutdown budget.");
        }
    }

    internal Task WhenConnected
    {
        get
        {
            lock (_gate)
                return _outbound is not null && _socket is { State: WebSocketState.Open } ? Task.CompletedTask : _hostConnectionAttached.Task;
        }
    }

    internal const int EnvelopeVersion = 1;

    // 30s: the extension-point channel also covers on-demand worker starts
    // (ADR 0035) — a cold spawn's handshake rides the same budget.
    internal static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The allowance added to a *declared* per-call budget so the caller's wait covers
    /// an on-demand worker start (ADR 0035) rather than charging that startup to the call. A
    /// tool declaration's timeout is the handler's budget — the worker enforces it from the
    /// moment the handler begins — so the kernel needs a bound that cannot fire first.
    ///
    /// It applies only when a caller supplied its own budget. Every other extension-point call
    /// (discovery, skills, triggers, hooks) has no declared handler budget to protect, and its
    /// existing ceiling already includes a cold spawn by design; adding the allowance there
    /// would silently double how long a wedged call blocks.</summary>
    private static readonly TimeSpan WorkerStartAllowance = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait the kernel applies to one extension-point call.</summary>
    private static TimeSpan CallWaitBudget(TimeSpan? timeout)
    {
        // No caller budget: the default already covers a cold start, so it is the ceiling.
        if (timeout is not { } handlerBudget) return InvokeTimeout;
        return handlerBudget + WorkerStartAllowance;
    }

    /// <summary>The best-effort budget for delivering one cancel instruction. It must never
    /// extend the caller's own deadline or host shutdown, so it is deliberately short.</summary>
    private static readonly TimeSpan CallCancellationBudget = TimeSpan.FromSeconds(2);

    /// <summary>How long a <c>host.repl.derive</c> instruction waits for the host's spawned /
    /// deriveFailed report before the derive is treated as failed (bounded by the session
    /// factory's startup timeout, which is the overall start budget).</summary>
    private static readonly TimeSpan ReplDeriveTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Internal test observability: completed by the detach finally of the live host
    /// connection, in the same locked section that clears the attach slot. Replaced with a fresh
    /// source when a connection is accepted, so the property always reflects the current
    /// connection (see <see cref="HostConnectionReleased"/>).</summary>
    private TaskCompletionSource _hostConnectionReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Internal test observability: completed when a host connection is accepted, in
    /// the same locked section that installs the socket. The next waiter always
    /// observes a fresh source.</summary>
    private TaskCompletionSource _hostConnectionAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ExtensionCallOutcome>> _pendingInvokes =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ActorCallOutcome>> _pendingActorInvokes =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ReplDeriveOutcome>> _pendingDerives =
        new(StringComparer.Ordinal);

    private Action<ActorWireHeader, byte[]>? _relayFrameHandler;

    internal void SetRelayFrameHandler(Action<ActorWireHeader, byte[]>? handler) =>
        Volatile.Write(ref _relayFrameHandler, handler);

    private const int OutboundCapacity = 512;

    private Channel<OutboundFrame>? _outbound;

    private readonly record struct OutboundFrame(WebSocketMessageType Type, byte[] Bytes);

    internal Task HostConnectionReleased
    {
        get
        {
            lock (_gate) return _hostConnectionReleased.Task;
        }
    }

    internal Task HostConnectionAttached
    {
        get
        {
            lock (_gate) return _hostConnectionAttached.Task;
        }
    }

    internal async Task<ExtensionCallOutcome> InvokeExtensionPointAsync(
        string pluginId,
        string exportName,
        string extensionPoint,
        JsonElement? request,
        CancellationToken cancellationToken,
        CancellationTokenSource lifetime,
        TimeSpan? timeout,
        string? cancellableCallId)
    {
        var socket = Socket;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ExtensionCallOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingInvokes[correlationId] = tcs;
        try
        {
            // Built inside the guard: a stop that disposed the generation's lifetime source
            // between the call's entry and this line is a host that is gone, reported as the
            // typed unavailable outcome below instead of an ObjectDisposedException escaping
            // the invoke path (AGENTS.md invariant 18).
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            // The caller's budget is the handler's, so the wait adds the startup allowance on
            // top: a short declaration must not time out because the worker was cold.
            budget.CancelAfter(CallWaitBudget(timeout));
            await using var registration = budget.Token.Register(
                static state => (state as TaskCompletionSource<ExtensionCallOutcome>)?.TrySetCanceled(),
                tcs);
            var payload = new HostInvokePayload(pluginId, exportName, extensionPoint, request);
            var delivered = await PushAsync(
                socket ?? throw new InvalidOperationException("The plugin host is not connected."),
                new ReplEnvelope(
                    EnvelopeVersion,
                    ReplMessageType.HostInvoke,
                    correlationId,
                    JsonSerializer.SerializeToElement(payload, ReplControlJsonContext.Default.HostInvokePayload)),
                budget.Token).ConfigureAwait(false);
            if (!delivered)
                return ExtensionCallOutcome.Error(
                    "plugin_unavailable",
                    $"The plugin host connection is not available ({extensionPoint}).");
            // The registration already races the reply on this completion source. A second
            // cancellable wait could discard a reply accepted before the deadline.
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (cancellableCallId is not null)
                await RequestCallCancellationAsync(socket, lifetime, pluginId, exportName, cancellableCallId).ConfigureAwait(false);
            return ExtensionCallOutcome.Error(
                "plugin_unavailable",
                "The plugin host stopped before the call completed.");
        }
        catch (ObjectDisposedException)
        {
            // The generation's lifetime source was disposed by StopCoreAsync while this call
            // was in flight: the host is gone, and the failure stays recoverable within the
            // turn (AGENTS.md invariant 18) instead of surfacing as a raw exception.
            return ExtensionCallOutcome.Error(
                "plugin_unavailable",
                "The plugin host stopped before the call completed.");
        }
        catch (OperationCanceledException) when (cancellableCallId is not null)
        {
            // Either the caller cancelled (turn cancellation) or the per-call budget
            // expired. The worker still holds the handler, so propagate the abort before
            // surfacing the outcome.
            await RequestCallCancellationAsync(socket, lifetime, pluginId, exportName, cancellableCallId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _pendingInvokes.TryRemove(KeyValuePair.Create(correlationId, tcs));
        }
    }

    internal async Task<ActorCallOutcome> InvokeActorAsync(
        string pluginId,
        string exportName,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        string callId,
        CancellationToken cancellationToken,
        CancellationTokenSource lifetime)
    {
        var socket = Socket;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ActorCallOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingActorInvokes[correlationId] = tcs;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            budget.CancelAfter(CallWaitBudget(TimeSpan.FromSeconds(30)));
            await using var registration = budget.Token.Register(
                static state => (state as TaskCompletionSource<ActorCallOutcome>)?.TrySetCanceled(),
                tcs);
            var frame = ActorWireProtocol.Encode(
                new ActorWireHeader(
                    Version: ActorWireProtocol.Version,
                    Type: ActorWireProtocol.InvokeType,
                    CorrelationId: correlationId,
                    PluginId: pluginId,
                    ExportName: exportName,
                    Specifier: specifier,
                    Actor: actor,
                    Method: method,
                    CallId: callId,
                    ArgumentCount: argumentCount),
                argumentsGraph);
            var delivered = await PushBinaryAsync(
                socket ?? throw new InvalidOperationException("The plugin host is not connected."),
                frame,
                budget.Token).ConfigureAwait(false);
            if (!delivered)
                return ActorCallOutcome.Error(
                    "plugin_unavailable",
                    "The plugin host connection is not available.");
            return await tcs.Task.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            await RequestCallCancellationAsync(socket, lifetime, pluginId, exportName, callId)
                .ConfigureAwait(false);
            return ActorCallOutcome.Error(
                "plugin_unavailable",
                "The plugin host stopped before the call completed.");
        }
        catch (ObjectDisposedException)
        {
            return ActorCallOutcome.Error(
                "plugin_unavailable",
                "The plugin host stopped before the call completed.");
        }
        catch (OperationCanceledException)
        {
            await RequestCallCancellationAsync(socket, lifetime, pluginId, exportName, callId)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            _pendingActorInvokes.TryRemove(KeyValuePair.Create(correlationId, tcs));
        }
    }

    /// <summary>Posts one best-effort cancel instruction for a call the kernel stopped waiting
    /// on. Bounded by its own short budget so shutdown can never be extended by a stalled
    /// host, and failures are logged: the caller's outcome is already decided.</summary>
    private async Task RequestCallCancellationAsync(WebSocket? socket, CancellationTokenSource lifetime, string pluginId, string exportName, string callId)
    {
        try
        {
            if (socket?.State != WebSocketState.Open) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            budget.CancelAfter(CallCancellationBudget);
            var payload = new HostInvokeCancelPayload(pluginId, exportName, callId);
            await PushAsync(
                socket,
                new ReplEnvelope(
                    EnvelopeVersion,
                    ReplMessageType.HostInvokeCancel,
                    Guid.NewGuid().ToString("N"),
                    JsonSerializer.SerializeToElement(payload, ReplControlJsonContext.Default.HostInvokeCancelPayload)),
                budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            logger.LogDebug(exception, "The cancel instruction for tool call '{CallId}' was not delivered.", callId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Propagating cancellation for tool call '{CallId}' failed.", callId);
        }
    }

    internal Task<ReplDeriveOutcome> RequestReplDeriveAsync(
        HostReplDerivePayload derive,
        CancellationTokenSource lifetime,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(derive);
        ArgumentException.ThrowIfNullOrWhiteSpace(derive.SessionId);
        ArgumentOutOfRangeException.ThrowIfNegative(derive.Generation);

        var socket = Socket;
        var key = DeriveKey(derive.SessionId, derive.Generation);
        var tcs = new TaskCompletionSource<ReplDeriveOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingDerives.TryAdd(key, tcs))
            throw new InvalidOperationException(
                $"A REPL derive is already in flight for session '{derive.SessionId}' generation {derive.Generation}.");

        return SendDeriveAsync(socket, derive, tcs, key, lifetime, cancellationToken);
    }

    private async Task<ReplDeriveOutcome> SendDeriveAsync(
        WebSocket? socket,
        HostReplDerivePayload derive,
        TaskCompletionSource<ReplDeriveOutcome> tcs,
        string key,
        CancellationTokenSource lifetime,
        CancellationToken cancellationToken)
    {
        try
        {
            // Built inside the guard: a stop that disposed the generation's lifetime source
            // between the call's entry and this line is a host that is gone, reported as the
            // typed failed outcome below instead of an ObjectDisposedException escaping the
            // derive path (AGENTS.md invariant 18).
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            timeout.CancelAfter(ReplDeriveTimeout);
            await using var registration = timeout.Token.Register(
                static state => (state as TaskCompletionSource<ReplDeriveOutcome>)?.TrySetCanceled(),
                tcs);
            if (!await PushAsync(
                socket ?? throw new InvalidOperationException("The plugin host is not connected."),
                new ReplEnvelope(
                    EnvelopeVersion,
                    ReplMessageType.HostReplDerive,
                    Guid.NewGuid().ToString("N"),
                    JsonSerializer.SerializeToElement(derive, ReplControlJsonContext.Default.HostReplDerivePayload)),
                timeout.Token).ConfigureAwait(false))
                return ReplDeriveOutcome.DeriveFailed("The plugin host connection closed.");
            return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The generation's lifetime source was disposed by StopCoreAsync while this derive
            // was in flight: the host is gone, and the failure stays recoverable — the session
            // factory falls back to a kernel-derived REPL — instead of surfacing as a raw
            // exception (AGENTS.md invariant 18).
            return ReplDeriveOutcome.DeriveFailed("The plugin host stopped before the derive completed.");
        }
        finally
        {
            _pendingDerives.TryRemove(KeyValuePair.Create(key, tcs));
        }
    }

    private static string DeriveKey(string sessionId, int generation)
    {
        return $"{sessionId}\u0000{generation.ToString(CultureInfo.InvariantCulture)}";
    }

    internal async Task AttachAsync(WebSocket socket, CancellationToken cancellationToken,
        CancellationToken generation, Func<bool> isCurrent, Action<string> handle, Action release,
        Action<byte[]>? handleBinary = null)
    {
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation);
        bool refused;
        Task writer = Task.CompletedTask;
        lock (_gate)
        {
            refused = _socket is not null || generation.IsCancellationRequested;
            if (!refused)
            {
                // The accept completes the attach signal and swaps a fresh source in the same
                // locked section that installs the socket, so one await observes one accept.
                _hostConnectionAttached.TrySetResult();
                _hostConnectionAttached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // A fresh release signal per accepted connection: tests capture it before
                // detaching and await it instead of polling re-attach attempts.
                _hostConnectionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _socket = socket;
                // A WebSocket permits one outstanding send: every C#→host frame is
                // serialized through this bounded channel instead of concurrent direct
                // sends, which would fault with "already one outstanding send" the
                // moment a capability reply raced a hook request.
                _outbound = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(OutboundCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                });
                writer = WriteOutboundAsync(socket, _outbound, receive.Token);
            }
        }

        if (refused)
        {
            if (generation.IsCancellationRequested)
            {
                AbortSocket(socket);
                return;
            }
            logger.LogWarning("Refused a second plugin host attach while one is already live.");
            await RejectSecondAttachAsync(socket).ConfigureAwait(false);
            return;
        }

        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var frame = await ReplControlMessageReader
                    .ReadFrameAsync(
                        socket,
                        receive.Token,
                        allowBinary: true,
                        ActorWireProtocol.MaximumFrameBytes)
                    .ConfigureAwait(false);
                if (frame is null) break;
                if (generation.IsCancellationRequested || !isCurrent()) break;

                if (frame.Value.Type == WebSocketMessageType.Text)
                    handle(Encoding.UTF8.GetString(frame.Value.Bytes));
                else
                    handleBinary?.Invoke(frame.Value.Bytes);
            }
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested)
        {
            // A retired generation can have an idle socket even after its process exits.
        }
        catch (ObjectDisposedException) when (generation.IsCancellationRequested)
        {
            // A frame read right before stop can race coordinator disposal.
        }
        finally
        {
            lock (_gate)
            {
                _outbound?.Writer.TryComplete();
                _outbound = null;
                FailPending("The plugin host connection closed.");
            }
            try
            {
                await receive.CancelAsync().ConfigureAwait(false);
                await writer.ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    release();
                }
                finally
                {
                    lock (_gate)
                    {
                        _socket = null;
                        _hostConnectionReleased.TrySetResult();
                    }
                }
            }
        }
    }

    /// <summary>Closes a refused second host attach with a policy-violation status so the
    /// connecting side learns why it was rejected (mirrors the REPL session hosts).</summary>
    private static async Task RejectSecondAttachAsync(WebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(
                    WebSocketCloseStatus.PolicyViolation,
                    "A plugin host connection is already attached.",
                    CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is WebSocketException or InvalidOperationException)
        {
            // The rejected socket was already gone; the refusal needs no further delivery.
        }
    }

    private void AbortSocket(WebSocket socket)
    {
        try
        {
            socket.Abort();
        }
        catch (Exception exception) when (exception is WebSocketException or InvalidOperationException)
        {
            logger.LogDebug(exception, "The plugin host socket was already unavailable during abort.");
        }
    }

    /// <summary>Drains the outbound queue: one writer, one outstanding WebSocket send.
    /// Per-frame send budget bounds a host that stops reading; a send failure ends the
    /// loop and the disconnect path takes over.</summary>
    private async Task WriteOutboundAsync(
        WebSocket socket,
        Channel<OutboundFrame> channel,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using var sendBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sendBudget.CancelAfter(TimeSpan.FromSeconds(15));
                await socket
                    .SendAsync(frame.Bytes, frame.Type, true, sendBudget.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(exception, "The plugin host writer disconnected.");
                AbortSocket(socket);
            }
        }
        finally
        {
            // Completing the channel makes any late enqueue fail fast with
            // ChannelClosedException instead of blocking on a dead connection.
            channel.Writer.TryComplete();
        }
    }

    /// <summary>Signals the pending <c>host.repl.derive</c> completion that the host's spawned
    /// report for this session/generation has been fully processed (identity + broker policy
    /// registered). The report carries no correlation id (B5a), so the match is by session and
    /// generation.</summary>
    internal void CompleteDeriveSpawned(HostReplSpawnedPayload payload)
    {
        if (_pendingDerives.TryRemove(DeriveKey(payload.SessionId, payload.Generation), out var completion))
            completion.TrySetResult(ReplDeriveOutcome.Spawned(payload.Pid));
    }

    /// <summary>Signals the pending <c>host.repl.derive</c> completion that the host rejected the
    /// instruction before any pid existed. The report carries no correlation id (B5a), so the
    /// match is by session and generation; a stale failure (no pending derive) is ignored.</summary>
    private void CompleteDeriveFailed(HostReplDeriveFailedPayload? payload)
    {
        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.SessionId) ||
            string.IsNullOrWhiteSpace(payload.Message))
        {
            logger.LogWarning("Ignored a malformed host REPL deriveFailed report.");
            return;
        }

        logger.LogWarning(
            "The plugin host could not derive a REPL for session '{SessionId}' generation {Generation}: {Message}",
            payload.SessionId,
            payload.Generation,
            payload.Message);
        if (_pendingDerives.TryRemove(DeriveKey(payload.SessionId, payload.Generation), out var completion))
            completion.TrySetResult(ReplDeriveOutcome.DeriveFailed(payload.Message));
    }

    internal void HandleMessage(string text, Action<ReplEnvelope> dispatch)
    {
        ReplEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(text, ReplControlJsonContext.Default.ReplEnvelope)
                       ?? throw new JsonException("The envelope is null.");
        }
        catch (JsonException)
        {
            return;
        }

        switch (envelope.Type)
        {
            case ReplMessageType.HostInvokeResult:
            case ReplMessageType.HostInvokeError:
                CompletePending(envelope);
                break;
            case ReplMessageType.HostReplDeriveFailed:
                CompleteDeriveFailed(ParsePayload<HostReplDeriveFailedPayload>(envelope));
                break;
            default:
                dispatch(envelope);
                break;
        }
    }

    private void CompletePending(ReplEnvelope envelope)
    {
        if (envelope.CorrelationId is not { } correlationId) return;

        if (envelope.Type == ReplMessageType.HostInvokeError &&
            _pendingActorInvokes.TryRemove(correlationId, out var actorFailure))
        {
            var failure = ParsePayload<HostInvokeErrorPayload>(envelope);
            actorFailure.TrySetResult(ActorCallOutcome.Error(
                failure?.Code ?? "host_invoke_failed",
                failure?.Message ?? "the extension failed"));
            return;
        }
        if (envelope.Type == ReplMessageType.HostInvokeResult &&
            _pendingActorInvokes.TryRemove(correlationId, out var wrongActorResult))
        {
            wrongActorResult.TrySetResult(ActorCallOutcome.Error(
                "actor_result_encoding",
                "The Actor result was not encoded natively."));
            return;
        }
        if (!_pendingInvokes.TryRemove(correlationId, out var completion)) return;

        if (envelope.Type == ReplMessageType.HostInvokeResult)
        {
            var payload = ParsePayload<HostInvokeResultPayload>(envelope);
            completion.TrySetResult(ExtensionCallOutcome.Result(payload?.Value));
            return;
        }

        var error = ParsePayload<HostInvokeErrorPayload>(envelope);
        completion.TrySetResult(
            ExtensionCallOutcome.Error(error?.Code ?? "host_invoke_failed", error?.Message ?? "the extension failed"));
    }

    internal void FailPending(string message)
    {
        foreach (var entry in _pendingInvokes)
            if (_pendingInvokes.TryRemove(entry))
                entry.Value.TrySetResult(ExtensionCallOutcome.Error("host_disconnected", message));

        foreach (var entry in _pendingActorInvokes)
            if (_pendingActorInvokes.TryRemove(entry))
                entry.Value.TrySetResult(ActorCallOutcome.Error("host_disconnected", message));

        foreach (var entry in _pendingDerives)
            if (_pendingDerives.TryRemove(entry))
                entry.Value.TrySetResult(ReplDeriveOutcome.DeriveFailed(message));
    }

    internal void HandleBinaryMessage(byte[] bytes)
    {
        if (!ActorWireProtocol.TryDecode(bytes, out var header, out var payload) || header is null) return;
        if (header.Type is ActorWireProtocol.RelayFrameType or ActorWireProtocol.RelayCloseType)
        {
            Volatile.Read(ref _relayFrameHandler)?.Invoke(header, payload);
            return;
        }
        if (header.Type != ActorWireProtocol.InvokeResultType ||
            header.CorrelationId is not { } correlationId ||
            !_pendingActorInvokes.TryRemove(correlationId, out var completion))
            return;
        if (header.Kind == "void")
        {
            completion.TrySetResult(payload.Length == 0
                ? ActorCallOutcome.Result("void", null)
                : ActorCallOutcome.Error("actor_result_encoding", "A void Actor result carried a value."));
            return;
        }
        if (header.Kind == "value" && payload.Length is > 0 and <= ActorWireProtocol.MaximumValueGraphBytes)
        {
            completion.TrySetResult(ActorCallOutcome.Result("value", payload));
            return;
        }
        completion.TrySetResult(ActorCallOutcome.Error(
            "actor_result_encoding",
            "Malformed Actor result."));
    }

    internal static T? ParsePayload<T>(ReplEnvelope envelope)
        where T : class
    {
        if (envelope.Payload is not { } payload) return null;

        return (T?)JsonSerializer.Deserialize(payload, JsonTypeInfoFor<T>());
    }

    private static JsonTypeInfo JsonTypeInfoFor<T>()
    {
        return typeof(T) switch
        {
            _ when typeof(T) == typeof(CapabilityInvokePayload) =>
                ReplControlJsonContext.Default.CapabilityInvokePayload,
            _ when typeof(T) == typeof(CapabilityResultPayload) =>
                ReplControlJsonContext.Default.CapabilityResultPayload,
            _ when typeof(T) == typeof(HostInvokeResultPayload) =>
                ReplControlJsonContext.Default.HostInvokeResultPayload,
            _ when typeof(T) == typeof(HostInvokeErrorPayload) =>
                ReplControlJsonContext.Default.HostInvokeErrorPayload,
            _ when typeof(T) == typeof(ExtensionRegistryPayload) =>
                ReplControlJsonContext.Default.ExtensionRegistryPayload,
            _ when typeof(T) == typeof(HostReplSpawnedPayload) =>
                ReplControlJsonContext.Default.HostReplSpawnedPayload,
            _ when typeof(T) == typeof(HostReplExitedPayload) =>
                ReplControlJsonContext.Default.HostReplExitedPayload,
            _ when typeof(T) == typeof(HostReplDeriveFailedPayload) =>
                ReplControlJsonContext.Default.HostReplDeriveFailedPayload,
            _ when typeof(T) == typeof(PluginTriggerPayload) =>
                ReplControlJsonContext.Default.PluginTriggerPayload,
            _ => throw new InvalidOperationException($"Unsupported extension payload type '{typeof(T).Name}'.")
        };
    }

    /// <summary>Enqueues one frame on the bounded outbound queue of the connection the frame
    /// was captured for. Returns whether the frame was accepted; a retired connection, a
    /// detached host, or a completed queue drops it, and callers that report delivery must
    /// branch on the result. The socket parameter is the generation fence: a call belongs to
    /// the connection generation that was live when its socket was captured, and a restart
    /// replaces both the socket and its queue — so a frame belonging to a retired generation
    /// is refused here instead of being written into the replacement host's queue.</summary>
    internal async Task<bool> PushAsync(WebSocket socket, ReplEnvelope envelope, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(envelope, ReplControlJsonContext.Default.ReplEnvelope);
        return await EnqueueAsync(
            socket,
            new OutboundFrame(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json)),
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<bool> PushBinaryAsync(WebSocket socket, byte[] frame, CancellationToken cancellationToken)
    {
        return EnqueueAsync(
            socket,
            new OutboundFrame(WebSocketMessageType.Binary, frame),
            cancellationToken);
    }

    private async Task<bool> EnqueueAsync(
        WebSocket socket,
        OutboundFrame frame,
        CancellationToken cancellationToken)
    {
        ChannelWriter<OutboundFrame>? writer;
        lock (_gate)
        {
            // Same lock as the capture: the frame is enqueued only while the connection it
            // belongs to still owns the outbound slot. The replacement host must never receive
            // a frame that a call issued against the retired connection.
            writer = ReferenceEquals(socket, Socket) ? _outbound?.Writer : null;
        }

        if (writer is null)
        {
            // No attached host writer for this generation (detached, never attached, or
            // replaced by a successor): nothing to send to.
            return false;
        }

        try
        {
            // Bounded with backpressure: a host that stops reading applies pressure to the
            // enqueueing callers instead of growing the queue without bound.
            await writer.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            // The writer loop ended (disconnect or stop): the frame has no destination.
            return false;
        }
    }
}
