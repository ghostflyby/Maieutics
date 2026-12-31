using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Maieutics.DenoRepl;
using Maieutics.Frontend;

namespace Maieutics.Control;

/// <summary>Owns the live REPL comm WebSocket connections shared by the control host and
/// the frontend comm router, so neither needs a construction-time reference to the other.</summary>
internal sealed class ReplCommConnections : IFrontendCommUplink, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Connection> _connections = new(StringComparer.Ordinal);

    internal async Task<Connection> RegisterAsync(string sessionId, WebSocket socket)
    {
        var connection = new Connection(socket);
        connection.Start();
        if (_connections.TryGetValue(sessionId, out var previous))
        {
            if (previous.State == WebSocketState.Open)
            {
                using var replacementBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await previous
                        .CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced", replacementBudget.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when
                    (exception is OperationCanceledException or WebSocketException or InvalidOperationException)
                {
                }
            }

            await previous.DisposeAsync().ConfigureAwait(false);
        }

        _connections[sessionId] = connection;
        return connection;
    }

    internal async ValueTask UnregisterAsync(string sessionId, Connection connection)
    {
        _connections.TryRemove(KeyValuePair.Create(sessionId, connection));
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    public async Task PushToReplAsync(
        string sessionId,
        ReplCommMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);
        if (!_connections.TryGetValue(sessionId, out var connection) || connection.State != WebSocketState.Open)
            throw new InvalidOperationException(
                $"Session '{sessionId}' does not have an open comm connection.");

        await connection.SendAsync(ReplCommCodec.Encode(message), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections.Values)
            await connection.DisposeAsync().ConfigureAwait(false);
        _connections.Clear();
    }

    internal sealed class Connection : IAsyncDisposable
    {
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly CancellationTokenSource _lifetime = new();
        private readonly Channel<OutgoingMessage> _outgoing;
        private readonly WebSocket _socket;
        private Task _writer = Task.CompletedTask;
        private int _disposed;

        internal Connection(WebSocket socket)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            _outgoing = Channel.CreateBounded<OutgoingMessage>(new BoundedChannelOptions(
                ReplControlLimits.QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        internal void Start()
        {
            _writer = RunWriterAsync();
        }

        internal WebSocketState State => _socket.State;

        internal Task SendTextAsync(string text, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(text);
            return SendAsync(
                Encoding.UTF8.GetBytes(text),
                WebSocketMessageType.Text,
                cancellationToken);
        }

        internal Task SendAsync(byte[] payload, CancellationToken cancellationToken)
        {
            return SendAsync(payload, WebSocketMessageType.Binary, cancellationToken);
        }

        private async Task SendAsync(
            byte[] payload,
            WebSocketMessageType messageType,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(payload);
            if (payload.Length > ReplControlLimits.MaximumCommMessageBytes)
                throw new InvalidOperationException("The comm message exceeds the maximum message size.");

            if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                throw new InvalidOperationException("The comm WebSocket is not open.");

            try
            {
                await _outgoing.Writer
                    .WriteAsync(new OutgoingMessage(payload, messageType), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw new InvalidOperationException("The comm WebSocket channel is closed.");
            }
        }

        internal Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string statusDescription,
            CancellationToken cancellationToken)
        {
            if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                return Task.CompletedTask;
            return _socket.CloseAsync(closeStatus, statusDescription, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                await _completion.Task.ConfigureAwait(false);
                return;
            }

            await _lifetime.CancelAsync().ConfigureAwait(false);
            _outgoing.Writer.TryComplete();
            try
            {
                await _writer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            _lifetime.Dispose();
            _completion.TrySetResult();
        }

        private async Task RunWriterAsync()
        {
            try
            {
                await foreach (var item in _outgoing.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                    await _socket
                        .SendAsync(item.Payload, item.MessageType, true, _lifetime.Token)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _completion.TrySetException(exception);
            }
        }

        private sealed record OutgoingMessage(byte[] Payload, WebSocketMessageType MessageType);
    }
}
