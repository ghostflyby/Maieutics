using Microsoft.Data.Sqlite;

namespace Maieutics.Persistence;

/// <summary>Keeps an LRU of idle family handles. The store lock serializes a family's
/// operations, and a checked-out connection is never an eviction candidate.</summary>
internal sealed class TranscriptConnectionCache(int capacity) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slots = new(capacity, capacity);
    private readonly LinkedList<SqliteConnection> _idle = [];
    private int _active;
    private bool _disposed;

    internal int OpenCount
    {
        get { lock (_gate) return _active + _idle.Count; }
    }

    internal Lease Enter(SqliteConnection connection)
    {
        _slots.Wait();
        try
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
        catch
        {
            _slots.Release();
            throw;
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
            if (connection.State == System.Data.ConnectionState.Open) _idle.AddLast(connection);
        }
        _slots.Release();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var connection in _idle) connection.Close();
            _idle.Clear();
            _slots.Dispose();
        }
    }

    internal readonly struct Lease(TranscriptConnectionCache? cache, SqliteConnection connection) : IDisposable
    {
        public void Dispose() => cache?.Return(connection);
    }
}
