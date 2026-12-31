using System.Text.Json;
using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>Publishes presentation frames onto a session's latest run stream and owns the
/// bounded per-session run announcements used by the events socket and the turn queue.
/// Exists independently of <see cref="FrontendSessionService" /> so presenters and gates
/// publish without depending on the session command layer.</summary>
internal sealed class FrontendRunStreams : IFrontendSessionFramePublisher
{
    private readonly Dictionary<string, SessionRunHub> _hubs = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();

    internal void Announce(AgentSessionId sessionId, FrontendRunStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        TaskCompletionSource<FrontendRunStream>? signal;
        lock (_gate)
        {
            var hub = HubForLock(sessionId.Value.ToString("N"));
            hub.Forgotten = false;
            hub.Latest = stream;
            signal = hub.Next;
            hub.Next = null;
        }
        signal?.TrySetResult(stream);
    }

    internal bool TryGetLatest(AgentSessionId sessionId, out FrontendRunStream? stream)
    {
        stream = LatestFor(sessionId.Value.ToString("N"));
        return stream is not null;
    }

    internal FrontendRunStream? LatestFor(string sessionKey)
    {
        lock (_gate)
        {
            return _hubs.GetValueOrDefault(sessionKey)?.Latest;
        }
    }

    internal void Forget(string sessionKey)
    {
        lock (_gate)
        {
            if (!_hubs.TryGetValue(sessionKey, out var hub)) return;
            if (hub.Latest is null or { Settled.IsCompleted: true })
            {
                hub.Forgotten = true;
                if (hub.Waiters == 0) _hubs.Remove(sessionKey);
            }
        }
    }

    public bool TryPublishPresentation(AgentSessionId sessionId, string type, JsonElement data)
    {
        var stream = LatestFor(sessionId.Value.ToString("N"));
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
        var key = sessionId.Value.ToString("N");
        Task<FrontendRunStream> next;
        SessionRunHub hub;
        lock (_gate)
        {
            hub = HubForLock(key);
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
                    _hubs.Remove(key);
            }
        }
    }

    private SessionRunHub HubForLock(string sessionKey)
    {
        if (!_hubs.TryGetValue(sessionKey, out var hub))
        {
            hub = new SessionRunHub();
            _hubs[sessionKey] = hub;
        }
        return hub;
    }

    private sealed class SessionRunHub
    {
        public FrontendRunStream? Latest;
        public TaskCompletionSource<FrontendRunStream>? Next;
        public int Waiters;
        public bool Forgotten;
    }
}
