namespace Maieutics.Frontend;

internal readonly record struct ReplyOnceKey(string ReplyId, string Scope);

internal sealed class ReplyOnceLedger
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ReplyOnceKey, ReplyOnceEntry> _entries = new();
    internal const int MaximumCompletedKeys = 512;

    internal async Task<ReplyOnceLease> AcquireAsync(
        ReplyOnceKey key,
        CancellationToken cancellationToken)
    {
        ReplyOnceEntry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var existing))
            {
                existing = new ReplyOnceEntry();
                _entries.Add(key, existing);
            }
            entry = existing;
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry);
            throw;
        }
        return new ReplyOnceLease(this, key, entry);
    }

    internal int EntryCount
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    internal void Release(ReplyOnceKey key, ReplyOnceEntry entry)
    {
        lock (_gate)
        {
            entry.Users--;
            if (entry.Users <= 0 && entry.Completed.Count == 0 &&
                _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                _entries.Remove(key);
        }
    }

    internal sealed class ReplyOnceEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly HashSet<string> Completed = new(StringComparer.Ordinal);
        internal int Users;
    }
}

internal sealed class ReplyOnceLease(
    ReplyOnceLedger owner,
    ReplyOnceKey key,
    ReplyOnceLedger.ReplyOnceEntry entry) : IDisposable
{
    private int _disposed;

    internal string[] Completed() => [.. entry.Completed];

    internal void Record(IEnumerable<string> keys)
    {
        var additions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var completedKey in keys)
            if (!entry.Completed.Contains(completedKey)) additions.Add(completedKey);
        if (entry.Completed.Count + additions.Count > ReplyOnceLedger.MaximumCompletedKeys)
            throw new FrontendFailureException(
                "render_unavailable",
                "The output renderer is unavailable; display the original Markdown.");
        foreach (var item in additions) entry.Completed.Add(item);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        entry.Gate.Release();
        owner.Release(key, entry);
    }
}
