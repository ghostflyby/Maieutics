using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>The display-plane surface for spawned child runs (ADR 0030 decisions 7 and 8):
/// renders every child event and lifecycle notification into frontend frames and forwards
/// them live into the stream of the child's owning session, so a child's activity flows on
/// that session's events socket under the child's own runId and concurrent sessions never
/// receive each other's children. When the owning session has no attached stream (headless
/// turns, or a detached child between runs), events fall back to a bounded per-child retained
/// buffer — a diagnostic store, not a protocol surface; the child run's own event channel
/// stays the semantic stream. The tap also maps each live child run to its owning session so
/// the run cancel endpoint can address children.</summary>
internal sealed class SubagentEventBuffer : IAgentSubagentEventSink, IAgentSubagentLifecycleSink
{
    private const int EventsPerChildCapacity = 512;
    private const int RetainedChildCapacity = 32;

    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, Queue<AgentEvent>> _children = new();
    private readonly Dictionary<AgentSessionId, FrontendRunStream> _streams = new();
    private readonly Dictionary<AgentRunId, AgentSessionId> _parentByChildRun = new();

    /// <summary>Diagnostic counter of settled notifications this tap accepted; incremented
    /// before the terminal frame is published so a missing frame with a count of one points
    /// at the stream, not at the Agent host.</summary>
    internal int SettledNotifications { get; private set; }

    /// <summary>Diagnostic count of attached session streams; a settled run detaches its own
    /// attachment, so a nonzero count after every run settled means a leaked routing entry.</summary>
    internal int AttachedStreamCount
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count;
            }
        }
    }

    /// <summary>Attaches a session's run stream as the destination of that session's child
    /// frames, replacing any previous attachment for the same session. Children never outlive
    /// the run that spawned them (join-before-complete), so a stale attachment publishes
    /// nothing; each new run re-attaches under its own session.</summary>
    internal void Attach(FrontendRunStream attachedStream)
    {
        ArgumentNullException.ThrowIfNull(attachedStream);
        lock (_gate)
        {
            _streams[attachedStream.SessionId] = attachedStream;
        }
    }

    /// <summary>Removes one session's attachment when it is still the one the settling run
    /// installed; a replacement attached in the meantime stays live.</summary>
    internal void Detach(AgentSessionId sessionId, FrontendRunStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_gate)
        {
            if (_streams.TryGetValue(sessionId, out var current) && ReferenceEquals(current, stream))
                _streams.Remove(sessionId);
        }
    }

    /// <inheritdoc />
    public ValueTask OnSubagentStartedAsync(
        AgentSessionId parentSessionId,
        AgentRunId? parentRunId,
        AgentSessionId childSessionId,
        AgentRunId childRunId,
        CancellationToken cancellationToken)
    {
        FrontendRunStream? target;
        lock (_gate)
        {
            target = ResolveStreamLocked(parentSessionId, parentRunId);
            // Live children are addressable for the cancel endpoint even when no stream is
            // attached: a detached child can be cancelled while its session runs nothing.
            _parentByChildRun[childRunId] = parentSessionId;
        }

        target?.PublishChildFrame(new FrontendEventFrame(
            "run.started",
            RunId: childRunId.Value.ToString("N")));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnSubagentEventAsync(
        AgentSessionId parentSessionId,
        AgentRunId? parentRunId,
        AgentSessionId childSessionId,
        AgentEvent agentEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        FrontendRunStream? target;
        lock (_gate)
        {
            target = ResolveStreamLocked(parentSessionId, parentRunId);
            // Without a live stream the events fall back to the bounded per-child retained
            // buffer; with one, the stream's own replay retention takes over.
            if (target is null)
                RetainLocked(childSessionId, agentEvent);
        }

        if (target is null)
            return ValueTask.CompletedTask;

        var rendered = AgentEventFrameMapper.Render(agentEvent);
        if (rendered is not null)
            target.PublishChildFrame(rendered);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnSubagentSettledAsync(
        AgentSessionId parentSessionId,
        AgentRunId? parentRunId,
        AgentSessionId childSessionId,
        AgentRunId childRunId,
        AgentSubagentStatus status,
        CancellationToken cancellationToken)
    {
        FrontendRunStream? target;
        lock (_gate)
        {
            target = ResolveStreamLocked(parentSessionId, parentRunId);
            _parentByChildRun.Remove(childRunId);
            SettledNotifications++;
        }

        // A child's terminal frame carries no sequence, mirroring the parent stream's
        // lifecycle frames; a cancelled child is a normal outcome, not a failure code.
        var terminalFrame = status == AgentSubagentStatus.Completed
            ? new FrontendEventFrame("run.completed", RunId: childRunId.Value.ToString("N"))
            : new FrontendEventFrame(
                "run.failed",
                RunId: childRunId.Value.ToString("N"),
                Code: status == AgentSubagentStatus.Cancelled ? "cancelled" : "task_failed",
                Message: $"The subagent run settled as {status}.");
        target?.PublishChildFrame(terminalFrame);
        return ValueTask.CompletedTask;
    }

    /// <summary>Resolves the owning session's attached stream for one child, or null when the
    /// session has no stream or its stream serves a different run than the child's parent.</summary>
    private FrontendRunStream? ResolveStreamLocked(AgentSessionId parentSessionId, AgentRunId? parentRunId)
    {
        if (!_streams.TryGetValue(parentSessionId, out var stream))
            return null;

        // A run-spawned child cannot outlive its parent run, so a stream serving another run
        // is a replacement that must not display this child's frames.
        return parentRunId is { } runId && stream.RunId != runId ? null : stream;
    }

    /// <summary>Resolves the owning session of one live child run, for the run cancel
    /// endpoint; null when no live child run is registered.</summary>
    internal bool TryGetParentSession(AgentRunId childRunId, out AgentSessionId parentSessionId)
    {
        lock (_gate)
        {
            return _parentByChildRun.TryGetValue(childRunId, out parentSessionId);
        }
    }

    /// <summary>Enumerates the child sessions with retained fallback events, oldest insertion
    /// first. Children forwarded live into a run stream are not retained here.</summary>
    internal IReadOnlyList<AgentSessionId> KnownChildren
    {
        get
        {
            lock (_gate)
            {
                return [.. _children.Keys];
            }
        }
    }

    /// <summary>Reads one child's retained fallback events in arrival order, or an empty list
    /// when the child is unknown or its buffer was evicted.</summary>
    internal IReadOnlyList<AgentEvent> Read(AgentSessionId childSessionId)
    {
        lock (_gate)
        {
            return _children.TryGetValue(childSessionId, out var buffer) ? [.. buffer] : [];
        }
    }

    private void RetainLocked(AgentSessionId childSessionId, AgentEvent agentEvent)
    {
        if (!_children.TryGetValue(childSessionId, out var buffer))
        {
            EvictOldestChildLocked();
            buffer = new Queue<AgentEvent>(EventsPerChildCapacity);
            _children[childSessionId] = buffer;
        }

        while (buffer.Count >= EventsPerChildCapacity)
            buffer.Dequeue();
        buffer.Enqueue(agentEvent);
    }

    private void EvictOldestChildLocked()
    {
        if (_children.Count < RetainedChildCapacity)
            return;

        var oldest = _children.Keys.First();
        _children.Remove(oldest);
    }
}
