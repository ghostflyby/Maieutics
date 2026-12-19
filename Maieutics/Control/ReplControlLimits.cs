using System.Buffers;
using System.Net.WebSockets;
using System.Text;

namespace Maieutics.Control;

internal static class ReplControlLimits
{
    internal const int MaximumInboundMessageBytes = 1024 * 1024;
    internal const int MaximumJsonDepth = 64;
    internal const int QueueCapacity = 64;

    /// <summary>Body ceiling for one resource read over <c>GET /v1/resource</c> (ADR 0026
    /// decision 5). Matches the read tool's per-call scan budget so a virtual resource can
    /// never dominate the channel.</summary>
    internal const int MaximumResourceBytes = 8 * 1024 * 1024;

    /// <summary>Upper bound for one bounded task wait request: a longer wait is a client
    /// misconfiguration, not a long-poll (each held request pins a control connection).</summary>
    internal const int MaximumTaskWaitMs = 600_000;

    /// <summary>Per-message ceiling for the dedicated comm WebSocket; owned beside the shared
    /// codec in <see cref="DenoRepl.ReplCommLimits"/> so both hops enforce one value. The
    /// control bus keeps its own 1 MiB ceiling (control messages are small).</summary>
    internal const int MaximumCommMessageBytes = DenoRepl.ReplCommLimits.MaximumMessageBytes;

    /// <summary>
    ///     How long a control request waits for a peer process to register before the kernel treats
    ///     it as unowned. A Deno child may connect its control socket before its parent finishes
    ///     registering the process id, but an unknown process must not hold a request open forever.
    /// </summary>
    internal static readonly TimeSpan PeerRegistrationWait = TimeSpan.FromSeconds(5);
}

internal static class ReplControlMessageReader
{
    private const int ReceiveBufferBytes = 64 * 1024;

    internal readonly record struct ReplControlFrame(WebSocketMessageType Type, byte[] Bytes);

    internal static async Task<string?> ReadAsync(
        WebSocket socket,
        CancellationToken cancellationToken)
    {
        var frame = await ReadFrameAsync(
            socket,
            cancellationToken,
            allowBinary: false,
            ReplControlLimits.MaximumInboundMessageBytes).ConfigureAwait(false);
        return frame is null ? null : Encoding.UTF8.GetString(frame.Value.Bytes);
    }

    internal static async Task<ReplControlFrame?> ReadFrameAsync(
        WebSocket socket,
        CancellationToken cancellationToken,
        bool allowBinary = false,
        int maximumBytes = ReplControlLimits.MaximumInboundMessageBytes)
    {
        using var rented = MemoryPool<byte>.Shared.Rent(ReceiveBufferBytes);
        var writer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(rented.Memory, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseOutputAsync(
                    socket,
                    WebSocketCloseStatus.NormalClosure,
                    "closed",
                    cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (result.MessageType != WebSocketMessageType.Text &&
                !(allowBinary && result.MessageType == WebSocketMessageType.Binary))
            {
                var description = allowBinary
                    ? "control messages must be text or binary"
                    : "control messages must be text";
                await CloseOutputAsync(
                    socket,
                    WebSocketCloseStatus.InvalidMessageType,
                    description,
                    cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (result.Count > maximumBytes - writer.WrittenCount)
            {
                await CloseOutputAsync(
                    socket,
                    WebSocketCloseStatus.MessageTooBig,
                    $"control message exceeds {maximumBytes} bytes",
                    cancellationToken).ConfigureAwait(false);
                return null;
            }

            writer.Write(rented.Memory.Span[..result.Count]);
            if (result.EndOfMessage)
                return new ReplControlFrame(result.MessageType, writer.WrittenSpan.ToArray());
        }
    }

    private static Task CloseOutputAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string description,
        CancellationToken cancellationToken)
    {
        return socket.State is WebSocketState.Open or WebSocketState.CloseReceived
            ? socket.CloseOutputAsync(status, description, cancellationToken)
            : Task.CompletedTask;
    }
}
