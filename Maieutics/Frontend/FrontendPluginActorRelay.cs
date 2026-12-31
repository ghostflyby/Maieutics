using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using Maieutics.Plugins;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>
///     Binary WebSocket frame relay between authenticated frontend clients and approved plugin
///     workers declaring <c>frontendActors</c>. Carries opaque binary Actor frames verbatim over
///     the plugin host's binary control channel without running a C# Actor runtime or
///     Base64-encoding binary payloads, while enforcing plugin identity, approval fingerprinting,
///     per-connection revocation teardown, frame size, message rate, backpressure, and
///     concurrency quotas at the Kestrel boundary.
/// </summary>
internal sealed class FrontendPluginActorRelay : IAsyncDisposable
{
    internal const int DefaultMaxRelaysPerPlugin = 8;
    internal const int DefaultMaxRelaysGlobal = 32;
    internal const int DefaultMaxFrameBytes = ActorWireProtocol.MaximumRelayFrameBytes;
    internal const int DefaultMaxMessagesPerSecond = 128;
    internal const int DefaultOutboundQueueCapacity = 64;

    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HostCloseNotifyTimeout = TimeSpan.FromSeconds(2);

    private readonly PluginHostManager _pluginHosts;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FrontendPluginActorRelay> _logger;
    private readonly int _maxRelaysPerPlugin;
    private readonly int _maxRelaysGlobal;
    private readonly int _maxFrameBytes;
    private readonly int _maxMessagesPerSecond;
    private readonly int _outboundQueueCapacity;
    private readonly Lock _quotaGate = new();
    private readonly Dictionary<string, int> _relaysByPlugin = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _activeRelays = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private int _totalRelays;
    private int _disposeState;

    public FrontendPluginActorRelay(
        PluginHostManager pluginHosts,
        TimeProvider timeProvider,
        ILogger<FrontendPluginActorRelay> logger)
        : this(
            pluginHosts,
            timeProvider,
            logger,
            DefaultMaxRelaysPerPlugin,
            DefaultMaxRelaysGlobal,
            DefaultMaxFrameBytes,
            DefaultMaxMessagesPerSecond,
            DefaultOutboundQueueCapacity)
    {
    }

    internal FrontendPluginActorRelay(
        PluginHostManager pluginHosts,
        TimeProvider timeProvider,
        ILogger<FrontendPluginActorRelay> logger,
        int maxRelaysPerPlugin,
        int maxRelaysGlobal,
        int maxFrameBytes,
        int maxMessagesPerSecond,
        int outboundQueueCapacity)
    {
        ArgumentNullException.ThrowIfNull(pluginHosts);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxRelaysPerPlugin, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxRelaysGlobal, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFrameBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxMessagesPerSecond, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(outboundQueueCapacity, 0);

        _pluginHosts = pluginHosts;
        _timeProvider = timeProvider;
        _logger = logger;
        _maxRelaysPerPlugin = Math.Min(maxRelaysPerPlugin, DefaultMaxRelaysGlobal);
        _maxRelaysGlobal = maxRelaysGlobal;
        _maxFrameBytes = Math.Min(maxFrameBytes, ActorWireProtocol.MaximumRelayFrameBytes);
        _maxMessagesPerSecond = maxMessagesPerSecond;
        _outboundQueueCapacity = outboundQueueCapacity;
    }

    internal void BeginShutdown()
    {
        _ = ObserveShutdownCancelAsync();
    }

    private async Task ObserveShutdownCancelAsync()
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Plugin actor relay shutdown cancellation faulted.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        var pending = _activeRelays.Values.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "One or more plugin actor relay sessions ended with an error during dispose.");
            }
        }

        _lifetime.Dispose();
    }

    internal async Task HandleWebSocketAsync(
        HttpContext context,
        string pluginId,
        string endpointName,
        string? workspaceRoot)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!IsValidPluginId(pluginId) || !IsValidEndpointName(endpointName))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.InvalidRequest, "Invalid plugin actor relay route."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        if (_lifetime.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var target = await _pluginHosts.ForWorkspace(workspaceRoot)
            .ResolveFrontendActorTargetAsync(pluginId, endpointName, context.RequestAborted)
            .ConfigureAwait(false);
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(
                new FrontendError(FrontendErrors.NotFound, "Frontend actor endpoint is unavailable or not approved."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        if (!TryAcquireQuota(pluginId))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsJsonAsync(
                new FrontendError("relay_quota_exceeded", "Too many concurrent plugin actor relay channels."),
                FrontendCoreJsonContext.Default.FrontendError).ConfigureAwait(false);
            return;
        }

        var relayId = Guid.NewGuid().ToString("N");
        var sessionTask = RunRelaySessionAsync(context, target, relayId);
        _activeRelays[relayId] = sessionTask;
        try
        {
            await sessionTask.ConfigureAwait(false);
        }
        finally
        {
            _activeRelays.TryRemove(KeyValuePair.Create(relayId, sessionTask));
            ReleaseQuota(pluginId);
        }
    }

    private async Task RunRelaySessionAsync(
        HttpContext context,
        FrontendActorRelayTarget target,
        string relayId)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await RunRelayWebSocketAsync(socket, target, relayId, context.RequestAborted).ConfigureAwait(false);
    }

    internal async Task RunRelayWebSocketAsync(
        WebSocket socket,
        FrontendActorRelayTarget target,
        string relayId,
        CancellationToken requestAborted)
    {
        using var session = new RelaySessionControl(
            requestAborted,
            _lifetime.Token,
            target.HostLifetime,
            _outboundQueueCapacity,
            _maxFrameBytes);
        using var uplinkCts = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted,
            _lifetime.Token,
            target.HostLifetime);

        using var registration = target.Host.RegisterRelaySession(
            target,
            relayId,
            session.HandleHostFrame);

        if (registration is null)
        {
            await CloseSocketSafelyAsync(
                socket,
                WebSocketCloseStatus.PolicyViolation,
                "Plugin approval or lifecycle changed before relay open.").ConfigureAwait(false);
            return;
        }

        var opened = await target.Host.SendRelayFrameAsync(
            target.HostSocket,
            new ActorWireHeader(
                Version: ActorWireProtocol.Version,
                Type: ActorWireProtocol.RelayOpenType,
                PluginId: target.PluginId,
                ExportName: target.WorkerExportName,
                Actor: target.ActorExportName,
                RelayId: relayId),
            ReadOnlySpan<byte>.Empty,
            session.DownlinkToken).ConfigureAwait(false);

        if (!opened)
        {
            await CloseSocketSafelyAsync(
                socket,
                WebSocketCloseStatus.EndpointUnavailable,
                "Plugin host connection is unavailable.").ConfigureAwait(false);
            return;
        }

        var revocationWatcher = WatchRevocationAsync(registration.Revoked, session.TriggerStop, session.DownlinkToken);
        var downlink = WriteOutboundAsync(socket, session.OutboundReader, session.TriggerStop, session.DownlinkToken);
        var uplink = ReadInboundAsync(socket, target, relayId, session.TriggerStop, uplinkCts.Token);

        try
        {
            await Task.WhenAny(downlink, uplink, revocationWatcher, session.Stopped).ConfigureAwait(false);
        }
        finally
        {
            await session.StopDownlinkAsync().ConfigureAwait(false);

            await ObserveSafelyAsync(downlink).ConfigureAwait(false);
            await ObserveSafelyAsync(revocationWatcher).ConfigureAwait(false);

            // Send host close notification immediately so the plugin worker releases its port
            // without waiting for the frontend's WebSocket close handshake.
            if (session.TryClaimHostCloseNotification())
            {
                using var notifyCts = new CancellationTokenSource(HostCloseNotifyTimeout);
                try
                {
                    await target.Host.SendRelayFrameAsync(
                        target.HostSocket,
                        new ActorWireHeader(
                            Version: ActorWireProtocol.Version,
                            Type: ActorWireProtocol.RelayCloseType,
                            PluginId: target.PluginId,
                            ExportName: target.WorkerExportName,
                            RelayId: relayId,
                            Code: "relay_closed",
                            Message: session.CloseReason),
                        ReadOnlySpan<byte>.Empty,
                        notifyCts.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }

            // Write the WebSocket close frame before scheduling uplink cancellation,
            // because canceling ManagedWebSocket.ReceiveAsync immediately aborts the TCP
            // socket with RST and can race ahead of the unread close frame.
            await CloseSocketSafelyAsync(socket, session.CloseStatus, session.CloseReason).ConfigureAwait(false);

            if (!uplink.IsCompleted)
            {
                try
                {
                    uplinkCts.CancelAfter(TimeSpan.FromSeconds(1));
                }
                catch (ObjectDisposedException)
                {
                }
            }

            await ObserveSafelyAsync(uplink).ConfigureAwait(false);
        }
    }

    private static async Task WatchRevocationAsync(
        Task<string> revoked,
        Action<WebSocketCloseStatus, string, bool> triggerStop,
        CancellationToken cancellationToken)
    {
        try
        {
            var reason = await revoked.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(reason, "disposed", StringComparison.Ordinal))
                triggerStop(WebSocketCloseStatus.PolicyViolation, SanitizeCloseDescription($"Plugin relay revoked: {reason}"), false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WriteOutboundAsync(
        WebSocket socket,
        ChannelReader<ReadOnlyMemory<byte>> reader,
        Action<WebSocketCloseStatus, string, bool> triggerStop,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using var sendBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sendBudget.CancelAfter(SendTimeout);
                await socket.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, sendBudget.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is WebSocketException or InvalidOperationException or OperationCanceledException)
        {
            triggerStop(WebSocketCloseStatus.EndpointUnavailable, "Frontend relay write failed.", false);
        }
    }

    private async Task ReadInboundAsync(
        WebSocket socket,
        FrontendActorRelayTarget target,
        string relayId,
        Action<WebSocketCloseStatus, string, bool> triggerStop,
        CancellationToken cancellationToken)
    {
        var windowStart = _timeProvider.GetTimestamp();
        var windowMessages = 0;
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var read = await ReadBinaryFrameAsync(socket, _maxFrameBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (read.IsClosed)
                {
                    triggerStop(WebSocketCloseStatus.NormalClosure, "Closed by peer.", false);
                    return;
                }

                if (read.ViolationStatus is { } violation)
                {
                    triggerStop(violation, read.ViolationMessage ?? "Relay protocol violation.", false);
                    return;
                }

                var now = _timeProvider.GetTimestamp();
                if (_timeProvider.GetElapsedTime(windowStart, now) >= TimeSpan.FromSeconds(1))
                {
                    windowStart = now;
                    windowMessages = 0;
                }

                if (++windowMessages > _maxMessagesPerSecond)
                {
                    triggerStop(WebSocketCloseStatus.PolicyViolation, "Relay inbound message rate exceeded.", false);
                    return;
                }

                var delivered = await target.Host.SendRelayFrameAsync(
                    target.HostSocket,
                    new ActorWireHeader(
                        Version: ActorWireProtocol.Version,
                        Type: ActorWireProtocol.RelayFrameType,
                        PluginId: target.PluginId,
                        ExportName: target.WorkerExportName,
                        RelayId: relayId),
                    read.Payload,
                    cancellationToken).ConfigureAwait(false);
                if (!delivered)
                {
                    triggerStop(WebSocketCloseStatus.EndpointUnavailable, "Plugin host connection closed.", false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is WebSocketException or InvalidOperationException)
        {
            triggerStop(WebSocketCloseStatus.NormalClosure, "Frontend disconnected.", false);
        }
    }

    private readonly record struct RelayReadResult(
        bool IsClosed,
        byte[] Payload,
        WebSocketCloseStatus? ViolationStatus,
        string? ViolationMessage)
    {
        internal static RelayReadResult Closed() => new(true, [], null, null);
        internal static RelayReadResult Frame(byte[] payload) => new(false, payload, null, null);
        internal static RelayReadResult Violation(WebSocketCloseStatus status, string message) =>
            new(false, [], status, message);
    }

    private static async Task<RelayReadResult> ReadBinaryFrameAsync(
        WebSocket socket,
        int maxFrameBytes,
        CancellationToken cancellationToken)
    {
        using var rented = MemoryPool<byte>.Shared.Rent(64 * 1024);
        var writer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(rented.Memory, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return RelayReadResult.Closed();

            if (result.MessageType != WebSocketMessageType.Binary)
                return RelayReadResult.Violation(
                    WebSocketCloseStatus.PolicyViolation,
                    "Plugin actor relay accepts binary WebSocket frames only.");

            if (result.Count > maxFrameBytes - writer.WrittenCount)
                return RelayReadResult.Violation(
                    WebSocketCloseStatus.MessageTooBig,
                    $"Relay frame exceeds {maxFrameBytes} bytes.");

            writer.Write(rented.Memory.Span[..result.Count]);
            if (result.EndOfMessage)
                return RelayReadResult.Frame(writer.WrittenSpan.ToArray());
        }
    }

    private bool TryAcquireQuota(string pluginId)
    {
        lock (_quotaGate)
        {
            if (_totalRelays >= _maxRelaysGlobal) return false;
            var current = _relaysByPlugin.GetValueOrDefault(pluginId);
            if (current >= _maxRelaysPerPlugin) return false;
            _relaysByPlugin[pluginId] = current + 1;
            _totalRelays++;
            return true;
        }
    }

    private void ReleaseQuota(string pluginId)
    {
        lock (_quotaGate)
        {
            if (_totalRelays > 0) _totalRelays--;
            if (_relaysByPlugin.TryGetValue(pluginId, out var current))
            {
                if (current <= 1) _relaysByPlugin.Remove(pluginId);
                else _relaysByPlugin[pluginId] = current - 1;
            }
        }
    }

    private static async Task CloseSocketSafelyAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string description)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        using var timeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            await socket.CloseOutputAsync(status, SanitizeCloseDescription(description), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
        }
    }

    private async Task ObserveSafelyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Frontend plugin actor relay pump exited with an error.");
        }
    }

    private static bool IsValidPluginId(string pluginId) =>
        pluginId.Length is > 0 and <= 128 &&
        !pluginId.Any(character => char.IsControl(character) || character is '/' or '\\');

    private static bool IsValidEndpointName(string endpointName) =>
        endpointName.Length is > 0 and <= 64 &&
        char.IsAsciiLetterLower(endpointName[0]) &&
        endpointName.All(character =>
            char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    private static string SanitizeCloseDescription(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Relay closed.";
        var clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 120 ? clean : clean[..120];
    }

    private sealed class RelaySessionControl : IDisposable
    {
        private readonly CancellationTokenSource _downlinkCts;
        private readonly Channel<ReadOnlyMemory<byte>> _outbound;
        private readonly int _maxFrameBytes;
        private readonly RelayCloseState _closeState = new();
        private readonly TaskCompletionSource _stopSignal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hostNotifiedClose;

        internal RelaySessionControl(
            CancellationToken requestAborted,
            CancellationToken relayLifetime,
            CancellationToken hostLifetime,
            int outboundQueueCapacity,
            int maxFrameBytes)
        {
            _downlinkCts = CancellationTokenSource.CreateLinkedTokenSource(
                requestAborted,
                relayLifetime,
                hostLifetime);
            // BoundedChannelFullMode.Wait makes non-blocking TryWrite return false on saturation
            // so protocol backpressure closes the connection with PolicyViolation instead of dropping frames.
            _outbound = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(outboundQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            _maxFrameBytes = maxFrameBytes;
        }

        internal CancellationToken DownlinkToken => _downlinkCts.Token;
        internal ChannelReader<ReadOnlyMemory<byte>> OutboundReader => _outbound.Reader;
        internal Task Stopped => _stopSignal.Task;
        internal WebSocketCloseStatus CloseStatus => _closeState.Status;
        internal string CloseReason => _closeState.Reason;

        internal bool TryClaimHostCloseNotification() =>
            Interlocked.Exchange(ref _hostNotifiedClose, 1) == 0;

        internal void TriggerStop(WebSocketCloseStatus status, string reason, bool fromHost = false)
        {
            if (fromHost) Interlocked.Exchange(ref _hostNotifiedClose, 1);
            _closeState.TrySet(status, reason);
            _outbound.Writer.TryComplete();
            _stopSignal.TrySetResult();
            try
            {
                _downlinkCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal void HandleHostFrame(ActorWireHeader header, ReadOnlyMemory<byte> payload)
        {
            if (header.Type == ActorWireProtocol.RelayCloseType)
            {
                var status = header.Code is "actor_not_found" or "actor_forbidden" or "relay_protocol_error"
                    ? WebSocketCloseStatus.PolicyViolation
                    : WebSocketCloseStatus.NormalClosure;
                var reason = SanitizeCloseDescription(header.Message ?? header.Code ?? "Actor relay closed.");
                TriggerStop(status, reason, fromHost: true);
                return;
            }

            if (header.Type != ActorWireProtocol.RelayFrameType) return;
            if (payload.Length > _maxFrameBytes)
            {
                TriggerStop(WebSocketCloseStatus.MessageTooBig, "Relay frame exceeds maximum size.");
                return;
            }

            if (!_outbound.Writer.TryWrite(payload))
            {
                TriggerStop(WebSocketCloseStatus.PolicyViolation, "Relay outbound backpressure exceeded.");
            }
        }

        internal async Task StopDownlinkAsync()
        {
            _outbound.Writer.TryComplete();
            try
            {
                await _downlinkCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose() => _downlinkCts.Dispose();
    }

    private sealed class RelayCloseState
    {
        private readonly Lock _gate = new();
        private bool _set;
        private WebSocketCloseStatus _status = WebSocketCloseStatus.NormalClosure;
        private string _reason = "Relay closed.";

        internal WebSocketCloseStatus Status
        {
            get { lock (_gate) return _status; }
        }

        internal string Reason
        {
            get { lock (_gate) return _reason; }
        }

        internal void TrySet(WebSocketCloseStatus status, string reason)
        {
            lock (_gate)
            {
                if (_set) return;
                _set = true;
                _status = status;
                _reason = reason;
            }
        }
    }
}
