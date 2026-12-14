using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Maieutics.Persistence;

/// <summary>Keeps an LRU of idle family handles. The store lock serializes a family's
/// operations, and a checked-out connection is never an eviction candidate.</summary>
internal sealed class TranscriptConnectionCache(int capacity) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Channel<bool> _slots = Channel.CreateBounded<bool>(capacity);
    private readonly LinkedList<SqliteConnection> _idle = [];
    private int _active;
    private bool _disposed;

    internal int OpenCount
    {
        get { lock (_gate) return _active + _idle.Count; }
    }

    internal async ValueTask<Reservation> ReserveAsync()
    {
        try
        {
            await _slots.Writer.WriteAsync(true).ConfigureAwait(false);
            return new Reservation(this);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(TranscriptConnectionCache));
        }
    }

    internal readonly struct Reservation(TranscriptConnectionCache owner) : IDisposable
    {
        public void Dispose() => owner._slots.Reader.TryRead(out _);
    }

    internal Lease Enter(SqliteConnection connection)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_idle.Remove(connection) && _active + _idle.Count >= capacity &&
                _idle.First is { } oldest)
            {
                oldest.Value.Close();
                _idle.RemoveFirst();
            }
            _active++;
            return new Lease(this, connection);
        }
    }

    internal void Remove(SqliteConnection connection)
    {
        lock (_gate) _idle.Remove(connection);
    }

    private void Return(SqliteConnection connection)
    {
        lock (_gate)
        {
            _active--;
            if (_disposed) connection.Close();
            else if (connection.State == System.Data.ConnectionState.Open) _idle.AddLast(connection);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _slots.Writer.TryComplete();
            foreach (var connection in _idle) connection.Close();
            _idle.Clear();
        }
    }

    internal readonly struct Lease(TranscriptConnectionCache? cache, SqliteConnection connection) : IDisposable
    {
        public void Dispose() => cache?.Return(connection);
    }
}
