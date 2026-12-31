using System.Collections.Concurrent;
using System.Text.Json;
using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>Publishes presentation frames onto a session's latest run stream and owns the
/// bounded per-session run announcements used by the events socket and the turn queue.
/// Exists independently of <see cref="FrontendSessionService" /> so presenters and gates
/// publish without depending on the session command layer.</summary>
internal sealed class FrontendRunStreams : IFrontendSessionFramePublisher
{
    private readonly ConcurrentDictionary<string, SessionRunHub> _hubs = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();

    internal void Announce(AgentSessionId sessionId, FrontendRunStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        TaskCompletionSource<FrontendRunStream>? signal;
        lock (_gate)
        {
            var hub = HubFor(sessionId);
            hub.Forgotten = false;
            hub.Latest = stream;
            signal = hub.Next;
            hub.Next = null;
        }
        signal?.TrySetResult(stream);
    }

    internal bool TryGetLatest(AgentSessionId sessionId, out FrontendRunStream? stream)
    {
        var latest = _hubs.GetValueOrDefault(sessionId.Value.ToString("N"))?.Latest;
        stream = latest;
        return latest is not null;
    }

    internal FrontendRunStream? LatestFor(string sessionKey) =>
        _hubs.GetValueOrDefault(sessionKey)?.Latest;

    internal void Forget(string sessionKey)
    {
        lock (_gate)
        {
            if (!_hubs.TryGetValue(sessionKey, out var hub)) return;
            if (hub.Latest is null or { Settled.IsCompleted: true })
            {
                hub.Forgotten = true;
                if (hub.Waiters == 0) _hubs.TryRemove(sessionKey, out _);
            }
        }
    }

    public bool TryPublishPresentation(AgentSessionId sessionId, string type, JsonElement data)
    {
        var stream = _hubs.GetValueOrDefault(sessionId.Value.ToString("N"))?.Latest;
        if (stream is null) return false;

        // The stream owns the terminal fence: once it published the run's terminal pair the
        // frame could only be ordered behind run.status idle, so the answer is false — the
        // presenters deny or cancel on it instead of waiting for an answer no client can give.
        return stream.TryPublishPresentationFrame(type, null, data, CancellationToken.None);
    }

    internal async Task<FrontendRunStream> WaitForRunAsync(
        AgentSessionId sessionId,
        FrontendRunStream? previous,
        CancellationToken cancellationToken)
    {
        Task<FrontendRunStream> next;
        SessionRunHub hub;
        lock (_gate)
        {
            hub = HubFor(sessionId);
            if (hub.Latest is { } latest && !ReferenceEquals(latest, previous)) return latest;
            next = (hub.Next ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            hub.Waiters++;
        }
        try { return await next.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                if (--hub.Waiters == 0 &&
                    (hub.Latest is null || (hub.Forgotten && hub.Latest.Settled.IsCompleted)))
                    _hubs.TryRemove(sessionId.Value.ToString("N"), out _);
            }
        }
    }

    private SessionRunHub HubFor(AgentSessionId sessionId)
    {
        return _hubs.GetOrAdd(sessionId.Value.ToString("N"), static _ => new SessionRunHub());
    }

    private sealed class SessionRunHub
    {
        public volatile FrontendRunStream? Latest;
        public TaskCompletionSource<FrontendRunStream>? Next;
        public int Waiters;
        public bool Forgotten;
    }
}
