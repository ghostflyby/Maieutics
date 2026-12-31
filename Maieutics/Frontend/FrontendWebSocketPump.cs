using System.Buffers;
using System.Net.WebSockets;

namespace Maieutics.Frontend;

internal sealed class FrontendWebSocketPump(WebSocket socket) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    internal async Task SendAsync(Func<Task> write, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { await write().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal async ValueTask SendTextAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { await socket.SendAsync(payload, WebSocketMessageType.Text, true, token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal static async Task DrainReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var buffer = MemoryPool<byte>.Shared.Rent(1024);
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket
                    .ReceiveAsync(buffer.Memory, cancellationToken)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
    }

    /// <summary>Sends the close frame with a bounded write: the events endpoint closes
    /// send-only (it never waits for the peer's handshake), but a dead socket must not
    /// hold the request's teardown open either.</summary>
    internal static async Task CloseSocketOutputAsync(
        WebSocket socket,
        WebSocketCloseStatus closeStatus,
        string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.CloseOutputAsync(closeStatus, description, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when
            (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
        }
    }

    /// <summary>Closes a frontend WebSocket with a bounded handshake: a vanished or
    /// suspended peer can stall the close for a TCP-retransmit scale of time, and the
    /// wait must never consume the host's shutdown budget.</summary>
    internal static async Task CloseSocketAsync(
        WebSocket socket,
        WebSocketCloseStatus closeStatus,
        string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.CloseAsync(closeStatus, description, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when
            (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
        {
            // The peer vanished, the close lost the race with a concurrent close, or
            // the handshake overran its budget; the request ends either way.
        }
    }
}
