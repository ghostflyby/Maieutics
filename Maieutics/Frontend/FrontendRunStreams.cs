using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>Publishes presentation frames onto a session's latest run stream and owns the
/// bounded per-session run announcements used by the events socket and the turn queue.
/// Exists independently of <see cref="FrontendSessionService" /> so presenters and gates
/// publish without depending on the session command layer.</summary>
internal sealed class FrontendRunStreams : IFrontendSessionFramePublisher
{
    private readonly ConcurrentDictionary<string, SessionRunHub> _hubs = new(StringComparer.Ordinal);

    internal void Announce(AgentSessionId sessionId, FrontendRunStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        HubFor(sessionId).Announce(stream);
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
        if (_hubs.TryGetValue(sessionKey, out var hub) && hub.Latest is null or { Settled.IsCompleted: true })
            _hubs.TryRemove(sessionKey, out _);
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
        var hub = HubFor(sessionId);
        var latest = hub.Latest;
        if (latest is not null && !ReferenceEquals(latest, previous))
        {
            hub.Drain();
            return latest;
        }

        return await hub.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    private SessionRunHub HubFor(AgentSessionId sessionId)
    {
        return _hubs.GetOrAdd(sessionId.Value.ToString("N"), static _ => new SessionRunHub());
    }

    /// <summary>One session's run announcements: the latest stream for immediate
    /// attachment and a small bounded buffer the events socket blocks on between runs.
    /// The latest announcement supersedes older ones, so the buffer is drained on the
    /// fast path and overflow drops the oldest entries instead of growing without
    /// bound when no socket is listening.</summary>
    private sealed class SessionRunHub
    {
        private readonly Lock _gate = new();

        private readonly Channel<FrontendRunStream> _announcements =
            Channel.CreateBounded<FrontendRunStream>(new BoundedChannelOptions(8)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

        private FrontendRunStream? _latest;

        public FrontendRunStream? Latest
        {
            get
            {
                lock (_gate)
                {
                    return _latest;
                }
            }
        }

        public void Announce(FrontendRunStream stream)
        {
            lock (_gate)
            {
                _latest = stream;
            }

            _announcements.Writer.TryWrite(stream);
        }

        /// <summary>Drops every buffered announcement, so a waiter that takes
        /// <see cref="Latest" /> directly does not observe superseded streams.</summary>
        public void Drain()
        {
            while (_announcements.Reader.TryRead(out _)) { }
        }

        public async Task<FrontendRunStream> ReadAsync(CancellationToken cancellationToken)
        {
            var stream = await _announcements.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            Drain();
            return stream;
        }
    }
}
