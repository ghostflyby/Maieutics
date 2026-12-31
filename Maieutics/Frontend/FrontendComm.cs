using System.Buffers.Binary;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Maieutics.DenoRepl;

namespace Maieutics.Frontend;

/// <summary>Forwards one frontend uplink comm frame to the session's REPL child.</summary>
internal interface IFrontendCommUplink
{
    Task PushToReplAsync(string sessionId, ReplCommMessage message, CancellationToken cancellationToken);
}

/// <summary>
///     One session's comm plane (ADR 0024): the live-comm registry, a bounded replay
///     buffer of downlink frames with dense per-session sequences, and the fan-out to
///     live comms-socket subscribers. The plane exists regardless of connections, so a
///     late or reconnecting client resumes from <c>sinceSeq</c>; overflow disconnects a
///     subscriber instead of dropping frames (invariant 16). Widget state lives in the
///     session's REPL process, so the plane is discarded when the active session changes.
/// </summary>
internal sealed class FrontendCommStream
{
    /// <summary>Frame-count retention; the byte budget below usually binds first.</summary>
    private const int ReplayRetentionFrames = 4096;

    /// <summary>Byte retention for the replay buffer: comm frames can carry multi-megabyte
    /// widget buffers, so retention is budgeted by size as well as count.</summary>
    private const long ReplayRetentionBytes = 64L * 1024 * 1024;

    internal const int SubscriberQueueCapacity = 1024;

    private readonly Lock _gate = new();
    private readonly Queue<CommRecord> _replay = new();
    private readonly List<Subscriber> _subscribers = [];
    private readonly Dictionary<string, string> _liveCommTargets = new(StringComparer.Ordinal);
    private readonly Queue<string> _liveCommOrder = [];
    private long _replayBytes;
    private long _nextSequence;
    private TaskCompletionSource _liveSetChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Internal test observability: completes on the next live-set mutation
    /// (open or forget). The completed source is swapped for a fresh one under the same
    /// lock as the mutation, so a captured task always observes exactly one later
    /// mutation — the completion notification for a live-set transition.</summary>
    internal Task LiveSetChanged
    {
        get
        {
            lock (_gate)
            {
                return _liveSetChanged.Task;
            }
        }
    }

    private void NotifyLiveSetChangedLocked()
    {
        _liveSetChanged.TrySetResult();
        _liveSetChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>One replayed downlink frame with its session-local sequence and the
    /// encoded frame size the retention budget is accountable for.</summary>
    internal sealed record CommRecord(long Sequence, ReplCommMessage Message, byte[] Payload)
    {
        internal long PayloadBytes => Payload.LongLength - FrontendCommEnvelope.SequenceBytes;
    }

    /// <summary>Accepts a downlink frame from the REPL, updates the registry for
    /// open/close, assigns the next sequence, and fans out to subscribers.</summary>
    internal void Publish(ReplCommMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_gate)
        {
            switch (message.Kind)
            {
                case ReplCommKind.Open:
                    if (!_liveCommTargets.ContainsKey(message.CommId))
                    {
                        _liveCommTargets[message.CommId] = message.TargetName ?? message.CommId;
                        _liveCommOrder.Enqueue(message.CommId);
                        NotifyLiveSetChangedLocked();
                    }

                    break;
                case ReplCommKind.Close:
                    if (_liveCommTargets.ContainsKey(message.CommId)) NotifyLiveSetChangedLocked();
                    ForgetComm(message.CommId);
                    break;
            }

            _nextSequence++;
            var record = new CommRecord(
                _nextSequence,
                message,
                FrontendCommEnvelope.Encode(_nextSequence, message));
            _replay.Enqueue(record);
            _replayBytes += record.PayloadBytes;
            while (_replay.Count > ReplayRetentionFrames || _replayBytes > ReplayRetentionBytes)
            {
                var oldest = _replay.Dequeue();
                _replayBytes -= oldest.PayloadBytes;
            }

            foreach (var subscriber in _subscribers)
                if (!subscriber.Channel.Writer.TryWrite(record))
                    subscriber.Faulted = true;

            for (var index = _subscribers.Count - 1; index >= 0; index--)
                if (_subscribers[index].Faulted)
                {
                    _subscribers[index].Channel.Writer.TryComplete(
                        new FrontendCommBackpressureException("The comms subscriber queue overflowed."));
                    _subscribers.RemoveAt(index);
                }
        }
    }

    /// <summary>Removes a comm from the registry on a frontend-initiated close; the
    /// authoritative downlink close is idempotent with this.</summary>
    internal void CloseComm(string commId)
    {
        lock (_gate)
        {
            if (_liveCommTargets.ContainsKey(commId)) NotifyLiveSetChangedLocked();
            ForgetComm(commId);
        }
    }

    /// <summary>
    ///     Attaches a subscriber, returning the retained records since
    ///     <paramref name="sinceSequence" />, the live queue continuing from the snapshot,
    ///     and whether the requested position precedes retained history (a gap the client
    ///     must surface instead of silently rendering).
    /// </summary>
    internal (IReadOnlyList<CommRecord> Initial, Channel<CommRecord> Channel, bool Truncated) Subscribe(
        long sinceSequence)
    {
        var channel = Channel.CreateBounded<CommRecord>(SubscriberQueueCapacity);
        lock (_gate)
        {
            _subscribers.Add(new Subscriber(channel));
            var initial = sinceSequence <= 0
                ? _replay.ToArray()
                : _replay.Where(record => record.Sequence > sinceSequence).ToArray();
            var earliestCursor = _replay.Count == 0 ? _nextSequence : _replay.Peek().Sequence - 1;
            return (initial, channel, sinceSequence < earliestCursor || sinceSequence > _nextSequence);
        }
    }

    /// <summary>Removes a subscriber when its WebSocket closes.</summary>
    internal void Unsubscribe(Channel<CommRecord> channel)
    {
        lock (_gate)
        {
            for (var index = _subscribers.Count - 1; index >= 0; index--)
                if (ReferenceEquals(_subscribers[index].Channel, channel))
                {
                    _subscribers[index].Channel.Writer.TryComplete();
                    _subscribers.RemoveAt(index);
                }
        }
    }

    /// <summary>Snapshot of currently open comms for the hello frame.</summary>
    internal IReadOnlyList<FrontendCommDescriptor> SnapshotLive()
    {
        lock (_gate)
        {
            return _liveCommOrder
                .Select(id => new FrontendCommDescriptor(id, _liveCommTargets[id]))
                .ToArray();
        }
    }

    private void ForgetComm(string commId)
    {
        if (!_liveCommTargets.Remove(commId)) return;

        var remaining = _liveCommOrder.Where(id => id != commId).ToArray();
        _liveCommOrder.Clear();
        foreach (var id in remaining) _liveCommOrder.Enqueue(id);
    }

    private sealed class Subscriber(Channel<CommRecord> channel)
    {
        internal Channel<CommRecord> Channel { get; } = channel;

        internal bool Faulted { get; set; }
    }

    /// <summary>Completes a subscriber's queue with this marker so its WebSocket handler can
    /// close the socket as a backpressure disconnect.</summary>
    internal sealed class FrontendCommBackpressureException : ChannelClosedException
    {
        internal FrontendCommBackpressureException(string message)
            : base(message)
        {
        }
    }
}

/// <summary>One currently open comm as announced in the hello frame.</summary>
internal sealed record FrontendCommDescriptor(
    [property: JsonPropertyName("commId")] string CommId,
    [property: JsonPropertyName("targetName")]
    string? TargetName);

/// <summary>The comms WebSocket hello: live identities plus replay status.</summary>
internal sealed record FrontendCommHello(
    [property: JsonPropertyName("live")] IReadOnlyList<FrontendCommDescriptor> Live,
    [property: JsonPropertyName("replayed")]
    bool Replayed,
    [property: JsonPropertyName("truncated")]
    bool Truncated);

/// <summary>
///     Receives uplink frames for kernel-owned comms (ADR 0038 stage 2): the
///     session's REPL is the first comm owner, not the only one — kernel-side UI
///     models register here and their uplink never travels to the child.
/// </summary>
internal interface IFrontendKernelCommOwner
{
    /// <summary>Handles one uplink frame (message or close) for a kernel-owned comm.</summary>
    ValueTask OnUplinkAsync(ReplCommMessage message, CancellationToken cancellationToken);
}

/// <summary>
///     Routes comm traffic between the REPL control host and the frontend comms plane
///     (ADR 0024). The downlink arrives through the host's <c>commFrontendSink</c>
///     delegate; the uplink is pushed into the child by the injected delegate so this
///     namespace never references <c>Control</c> directly. Kernel-owned comms (ADR 0038
///     stage 2) route their uplink to the registered owner instead of the child.
/// </summary>
internal sealed class FrontendCommRouter(IFrontendCommUplink uplink)
{
    /// <summary>The comm protocol version advertised in capabilities.</summary>
    internal const int Version = 1;

    private const int RetainedSessionPlanes = 4;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, FrontendCommStream> _planes = new(StringComparer.Ordinal);
    private readonly Queue<string> _planeOrder = [];
    private readonly Dictionary<(string SessionId, string CommId), IFrontendKernelCommOwner> _kernelOwners = new();

    internal FrontendCommRouter(Func<string, ReplCommMessage, CancellationToken, ValueTask> pushToChild)
        : this(new DelegateUplink(pushToChild))
    {
    }

    /// <summary>Downlink: a REPL comm frame arrived for a session. Widget state belongs to
    /// the session's REPL, so a session switch discards the previous plane.</summary>
    internal ValueTask AcceptFromReplAsync(
        string sessionId,
        ReplCommMessage message,
        CancellationToken cancellationToken)
    {
        PlaneFor(sessionId).Publish(message);
        return ValueTask.CompletedTask;
    }

    /// <summary>Downlink: a kernel-owned comm frame (ADR 0038 stage 2). An open records
    /// <paramref name="owner"/> as the comm's uplink destination; a close releases it.</summary>
    internal ValueTask PublishFromKernelAsync(
        string sessionId,
        ReplCommMessage message,
        IFrontendKernelCommOwner? owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        // The owner is registered before the open is published: a frontend that
        // learned the comm id from the live open must never win a race that
        // misroutes its first uplink frame to the child instead of the owner.
        lock (_gate)
        {
            var key = (sessionId, message.CommId);
            if (message.Kind == ReplCommKind.Open && owner is not null) _kernelOwners[key] = owner;
            if (message.Kind == ReplCommKind.Close) _kernelOwners.Remove(key);
        }

        PlaneFor(sessionId).Publish(message);
        return ValueTask.CompletedTask;
    }

    /// <summary>Uplink: validates the frame against the plane's registry and routes it —
    /// to the kernel owner when the comm is kernel-owned (ADR 0038 stage 2), otherwise
    /// into the session's REPL child. Rejections carry a stable code plus the comm id so
    /// the endpoint can answer with a typed comm.error frame.</summary>
    internal async ValueTask PushToReplAsync(
        string sessionId,
        ReplCommMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Kind == ReplCommKind.Open)
            throw new FrontendCommRejectException(
                FrontendErrors.InvalidRequest,
                message.CommId,
                "comm.open is REPL-originated only; the frontend cannot open comms.");

        var plane = PlaneFor(sessionId);
        if (plane.SnapshotLive().All(live => live.CommId != message.CommId))
            throw new FrontendCommRejectException(
                "comm_not_found",
                message.CommId,
                $"No open comm matches '{message.CommId}'.");

        IFrontendKernelCommOwner? owner;
        lock (_gate)
        {
            _kernelOwners.TryGetValue((sessionId, message.CommId), out owner);
        }

        if (owner is not null)
        {
            await owner.OnUplinkAsync(message, cancellationToken).ConfigureAwait(false);
            if (message.Kind == ReplCommKind.Close)
            {
                lock (_gate)
                {
                    _kernelOwners.Remove((sessionId, message.CommId));
                }

                plane.CloseComm(message.CommId);
            }

            return;
        }

        try
        {
            await uplink.PushToReplAsync(sessionId, message, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            throw new FrontendCommRejectException(
                "repl_unavailable",
                message.CommId,
                exception.Message);
        }

        // Only forget the comm once the close actually reached the child; a failed
        // push leaves it live in the REPL and the registry must keep saying so.
        if (message.Kind == ReplCommKind.Close) plane.CloseComm(message.CommId);
    }

    /// <summary>Returns the session's plane, creating it and recycling the oldest planes
    /// when sessions rotate beyond the retained window. Kernel-owned comms belong to
    /// their session's plane, so recycling drops their owners too — the owning model is
    /// not notified (a later uplink degrades to a typed comm_not_found); owners dispose
    /// through their own lifecycle, and a stale model's close publish may resurrect a
    /// fresh empty plane for the recycled session id (bounded by the retained window).
    /// </summary>
    internal FrontendCommStream PlaneFor(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (_planes.TryGetValue(sessionId, out var existing)) return existing;

            var plane = new FrontendCommStream();
            _planes[sessionId] = plane;
            _planeOrder.Enqueue(sessionId);
            while (_planeOrder.Count > RetainedSessionPlanes)
            {
                var oldest = _planeOrder.Dequeue();
                if (!string.Equals(oldest, sessionId, StringComparison.Ordinal))
                {
                    _planes.Remove(oldest);
                    foreach (var key in _kernelOwners.Keys.Where(key => key.SessionId == oldest).ToArray())
                    {
                        _kernelOwners.Remove(key);
                    }
                }
            }

            return plane;
        }
    }

    internal void Forget(string sessionId)
    {
        lock (_gate)
        {
            _planes.Remove(sessionId);
            for (var count = _planeOrder.Count; count > 0; count--)
            {
                var key = _planeOrder.Dequeue();
                if (key != sessionId) _planeOrder.Enqueue(key);
            }
            foreach (var key in _kernelOwners.Keys.Where(key => key.SessionId == sessionId).ToArray())
                _kernelOwners.Remove(key);
        }
    }

    private sealed class DelegateUplink(
        Func<string, ReplCommMessage, CancellationToken, ValueTask> pushToChild) : IFrontendCommUplink
    {
        public async Task PushToReplAsync(
            string sessionId,
            ReplCommMessage message,
            CancellationToken cancellationToken)
        {
            await pushToChild(sessionId, message, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
///     The frontend-hop framing around the shared comm codec: an 8-byte big-endian
///     session-local sequence prepended to the codec frame so clients can resume with
///     <c>sinceSeq</c>. Uplink frames carry sequence 0; the server assigns ordering.
/// </summary>
internal static class FrontendCommEnvelope
{
    internal const int SequenceBytes = 8;

    internal static byte[] Encode(long sequence, ReplCommMessage message)
    {
        var frame = ReplCommCodec.Encode(message);
        var payload = new byte[SequenceBytes + frame.Length];
        BinaryPrimitives.WriteUInt64BigEndian(payload, (ulong)sequence);
        frame.CopyTo(payload, SequenceBytes);
        return payload;
    }

    internal static (long Sequence, ReplCommMessage Message) Decode(byte[] payload)
    {
        if (payload.Length < SequenceBytes)
            throw new InvalidDataException("The comm frame is missing its envelope sequence.");

        var sequence = (long)BinaryPrimitives.ReadUInt64BigEndian(payload);
        return (sequence, ReplCommCodec.Decode(payload[SequenceBytes..]));
    }
}

/// <summary>Typed uplink rejection rendered as a comm.error frame with the offending comm id.</summary>
internal sealed class FrontendCommRejectException(string code, string commId, string message)
    : Exception(message)
{
    internal string Code { get; } = code;

    internal string CommId { get; } = commId;
}
