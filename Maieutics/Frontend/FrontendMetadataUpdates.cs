namespace Maieutics.Frontend;

/// <summary>Shares a metadata snapshot among viewers waiting on the same revision.
/// Each viewer owns its cancellation and the last one releases the snapshot.</summary>
internal sealed class FrontendMetadataUpdates
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Session, bool Plan, long Revision), PendingUpdate> _pending = [];

    internal async Task<FrontendEventFrame> WaitAsync(
        string sessionId, bool plan, long revision,
        Func<string, long, CancellationToken, Task> wait,
        Func<string, FrontendEventFrame> describe,
        CancellationToken token)
    {
        var key = (sessionId, plan, revision);
        PendingUpdate update;
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var pending))
            {
                pending = new PendingUpdate(() => describe(sessionId));
                _pending.Add(key, pending);
            }

            update = pending;
            update.Viewers++;
        }

        try
        {
            await wait(sessionId, revision, token).ConfigureAwait(false);
            return update.Snapshot.Value;
        }
        finally
        {
            lock (_gate)
                if (--update.Viewers == 0) _pending.Remove(key);
        }
    }

    private sealed class PendingUpdate(Func<FrontendEventFrame> describe)
    {
        internal Lazy<FrontendEventFrame> Snapshot { get; } = new(describe);
        internal int Viewers { get; set; }
    }
}
