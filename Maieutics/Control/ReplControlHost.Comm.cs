using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.DenoRepl;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Maieutics.Control;

/// <summary>
///     Dedicated WebSocket path for comm traffic between the host and a REPL child. This
///     channel is separate from the control bus: it carries comm messages only, with binary
///     buffers as native bytes (no base64). Messages use the shared fixed binary encoding
///     <see cref="ReplCommCodec"/>. The first frame after accept is a JSON hello declaring
///     the session id, verified against the peer process identity like the control bus.
/// </summary>
internal sealed partial class ReplControlHost
{
    private const string CommHelloProperty = "sessionId";

    private void MapCommEndpoint(WebApplication application)
    {
        application.Map("/comm", HandleCommWebSocketAsync);
    }

    private async Task HandleCommWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var peerProcessId = ReplControlPeerProcess.GetProcessId(context);
        var authorizedIdentity = context.Items.TryGetValue(AuthorizedIdentityItem, out var value) &&
                                 value is string identityValue
            ? identityValue
            : null;
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var sessionId = await ReceiveCommHelloAsync(socket, peerProcessId, authorizedIdentity, context.RequestAborted)
            .ConfigureAwait(false);
        if (sessionId is null)
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket
                    .CloseOutputAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "comm identity not established",
                        context.RequestAborted)
                    .ConfigureAwait(false);
            return;
        }

        var routingSessionId =
            (peerProcessId > 0 && _registry.TryGetOwnerSession(peerProcessId, out var ownerSession)) ||
            _registry.TryGetOwnerSessionByReplSession(sessionId, out ownerSession)
                ? ownerSession
                : sessionId;

        var connection = await _commConnections.RegisterAsync(routingSessionId, socket).ConfigureAwait(false);
        try
        {
            await connection.SendTextAsync(
                """{"type":"comm.ready"}""",
                context.RequestAborted).ConfigureAwait(false);
            while (socket.State == WebSocketState.Open)
            {
                var frames = await ReplCommFrameReader.ReadAsync(socket, context.RequestAborted).ConfigureAwait(false);
                if (frames is null) break;

                var message = ReplCommCodec.Decode(frames);
                await RouteCommToFrontendAsync(routingSessionId, message, context.RequestAborted).ConfigureAwait(false);
            }
        }
        finally
        {
            await _commConnections.UnregisterAsync(routingSessionId, connection).ConfigureAwait(false);
        }
    }

    /// <summary>Verifies the hello of one comm connection with the same trust posture as the
    /// control bus's session hello (ReplControlHost.ReceiveHelloAsync): pid ownership, a
    /// matching credential, or — only when the peer has no attestable identity — a live
    /// registered session. The output host is deliberately stricter; the three postures are a
    /// known divergence — align them only as a deliberate trust redesign.</summary>
    private async Task<string?> ReceiveCommHelloAsync(
        WebSocket socket,
        int peerProcessId,
        string? authorizedIdentity,
        CancellationToken ct)
    {
        var text = await ReplControlMessageReader.ReadAsync(socket, ct).ConfigureAwait(false);
        if (text is null) return null;

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(CommHelloProperty, out var session) ||
                session.GetString() is not { } sessionId || sessionId.IsWhiteSpace())
                return null;

            if ((peerProcessId > 0 && _registry.IsOwnedBy(peerProcessId, sessionId)) ||
                string.Equals(authorizedIdentity, sessionId, StringComparison.Ordinal) ||
                (peerProcessId <= 0 && authorizedIdentity is null && _registry.ContainsSession(sessionId)))
                return sessionId;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            document?.Dispose();
        }

        return null;
    }

    /// <summary>Pushes a comm message to the REPL child of a session over its comm WebSocket.</summary>
    internal Task PushCommMessageAsync(
        string sessionId,
        ReplCommMessage message,
        CancellationToken cancellationToken)
    {
        return _commConnections.PushToReplAsync(sessionId, message, cancellationToken);
    }

    private async ValueTask RouteCommToFrontendAsync(
        string sessionId,
        ReplCommMessage message,
        CancellationToken cancellationToken)
    {
        var sink = _commFrontendSink;
        if (sink is null) return;

        await sink(sessionId, message, cancellationToken).ConfigureAwait(false);
    }

}
