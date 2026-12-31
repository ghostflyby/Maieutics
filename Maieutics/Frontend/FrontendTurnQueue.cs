using Maieutics.Agent;
using Maieutics.Commands;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>
///     Server-side per-session queue of Agent turn items (ADR 0025). Queue state is keyed by
///     the parsed session identifier — the same normalization every route value gets — so
///     every accepted spelling of one session's id addresses one queue: capacity, snapshots,
///     and clears are per session, never per spelling. Each session owns a bounded FIFO
///     (capacity <see cref="Capacity" />) and at most one worker loop; the worker dequeues the
///     head, submits it through
///     <see cref="FrontendSessionService.StartTurnAsync" /> — the same path a direct
///     <c>POST /turns</c> takes, so the session's single-run gate stays the only
///     serialization point (invariant 4) — waits for the run to settle, and continues.
///     Direct turn submissions keep their busy rejection; when a direct submission races
///     the worker's dequeue, the worker waits the in-flight run out (bounded) and retries.
///     Queue state is server state: it survives client disconnects and reloads, and every
///     mutation publishes the session's full state as a <c>queue.updated</c> event frame
///     (no sequence number, idempotent full replacement). Phase 1 drops pending items on
///     session shutdown or queue disposal; durability across server restarts (SQLite) is
///     deferred.
/// </summary>
internal sealed class FrontendTurnQueue(
    FrontendSessionService service,
    MaieuticsAgentSessionManager sessionManager,
    ILogger<FrontendTurnQueue> logger) : IAsyncDisposable
{
    /// <summary>Bounded FIFO: at most this many items may be queued per session; an
    /// enqueue whose committed total would exceed it is rejected all-or-nothing.</summary>
    internal const int Capacity = 64;

    /// <summary>One POST carries at most one full queue's worth of items.</summary>
    internal const int MaxBatchItems = Capacity;

    /// <summary>Bounded recent outcomes, including active admissions. Expired correlations
    /// are explicit client failures, just like expired run replay.</summary>
    internal const int OutcomeRetention = 128;

    /// <summary>Submission retries after the first busy failure when a direct turn raced
    /// the dequeue; the session's in-flight run is waited out between attempts.</summary>
    private const int BusyRetryLimit = 3;

    private static readonly TimeSpan BusyWaitBudget = TimeSpan.FromSeconds(60);

    private readonly ILogger _logger = logger;
    private readonly Lock _gate = new();

    /// <summary>One queue state per session identifier: two spellings of one session's id
    /// must never own two queues. See <see cref="ParseSessionId" />. Internal as the worker
    /// wakeup tests' seam: they observe one session's worker completion task mid-flight.</summary>
    internal readonly Dictionary<AgentSessionId, SessionQueue> Sessions = new();

    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeState;

    /// <summary>Enqueues 1..64 turn texts atomically (all or nothing) and starts the
    /// session's worker when one is not already running. Positions in the answer are
    /// 1-based pending indices in run order.</summary>
    /// <exception cref="FrontendFailureException">The session is unresolvable, the batch
    /// shape or an item text is invalid, or the capacity would be exceeded.</exception>
    public FrontendQueueEnqueueResponse Enqueue(string sessionId, IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        return EnqueueSubmissions(sessionId,
            texts.Select(text => FrontendTurnSubmission.Create(text, null, service.MaxInputCharacters)).ToArray());
    }

    /// <summary>Captures validated structured or legacy inputs atomically; expansion happens in the worker.</summary>
    public FrontendQueueEnqueueResponse EnqueueSubmissions(string sessionId, IReadOnlyList<FrontendTurnSubmission> submissions)
    {
        service.EnsureSessionResolved(sessionId);
        if (submissions.Count == 0 || submissions.Count > MaxBatchItems)
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                $"The queue accepts between 1 and {MaxBatchItems} items per request.");

        // State is keyed by the parsed identity, not by the route spelling: the id parser
        // accepts uppercase hex, and both spellings must address one queue.
        var id = ParseSessionId(sessionId);
        foreach (var submission in submissions) ValidateItemText(submission.Text, id);
        var enqueuedAt = DateTimeOffset.UtcNow;
        var items = submissions
            .Select(submission => new QueuedItem(Guid.NewGuid().ToString("N"), submission, enqueuedAt))
            .ToArray();
        var state = GetOrAdd(id, pin: true);
        List<FrontendQueueEnqueuedItem> response;
        lock (state.Gate)
        {
            Interlocked.Decrement(ref state.Pins);
            // All-or-nothing: a batch that would exceed the capacity is rejected whole.
            if (state.Items.Count + items.Length > Capacity)
            {
                _logger.LogDebug(
                    "Rejected a turn queue batch of {Count} item(s) for session {SessionId}: {QueuedCount} of {Capacity} already queued.",
                    items.Length,
                    sessionId,
                    state.Items.Count,
                    Capacity);
                throw new FrontendFailureException(
                    FrontendErrors.QueueFull,
                    $"The session's turn queue is full ({state.Items.Count} queued of {Capacity}).");
            }

            response = new List<FrontendQueueEnqueuedItem>(items.Length);
            foreach (var item in items)
            {
                state.Items.Add(item);
                SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "queued"));
                response.Add(new FrontendQueueEnqueuedItem(item.Id, state.Items.Count));
            }

            EnsureLeaseLocked(id, state);
            EnsureWorkerLocked(id, state);
        }

        _logger.LogDebug(
            "Enqueued {Count} turn queue item(s) for session {SessionId} ({Capacity} item capacity).",
            items.Length,
            sessionId,
            Capacity);
        PublishChange(state);
        return new FrontendQueueEnqueueResponse(response);
    }

    /// <summary>Removes one queued item. The running item is not removable: clients cancel
    /// the run instead, and the queue clears the item when the run settles.</summary>
    /// <exception cref="FrontendFailureException">The session is unresolvable, the item is
    /// running (<c>item_running</c>), or no queued item matches the id.</exception>
    public void Remove(string sessionId, string itemId)
    {
        service.EnsureSessionResolved(sessionId);
        var state = GetOrAdd(ParseSessionId(sessionId));
        bool removed;
        lock (state.Gate)
        {
            var index = state.Items.FindIndex(item => item.Id == itemId);
            if (index >= 0)
            {
                state.Items.RemoveAt(index);
                SetOutcomeLocked(state, new FrontendQueueOutcome(itemId, "cancelled"));
                ReleaseLeaseWhenDrainedLocked(state);
                removed = true;
            }
            else if (state.Running is { } running && running.ItemId == itemId)
            {
                throw new FrontendFailureException(
                    FrontendErrors.ItemRunning,
                    "The queue item is running; cancel the run instead.");
            }
            else
            {
                throw new FrontendFailureException(
                    FrontendErrors.NotFound,
                    $"No queued item matches '{itemId}'.");
            }
        }

        if (removed)
            _logger.LogDebug("Removed turn queue item {ItemId} of session {SessionId}.", itemId, sessionId);

        PublishChange(state);
    }

    /// <summary>Clears every queued item; the running item is untouched and completes
    /// normally. Clearing an empty queue is a no-op and publishes nothing.</summary>
    public void Clear(string sessionId)
    {
        service.EnsureSessionResolved(sessionId);
        var state = GetOrAdd(ParseSessionId(sessionId));
        bool removed;
        var removedCount = 0;
        lock (state.Gate)
        {
            removed = state.Items.Count > 0;
            if (removed)
            {
                removedCount = state.Items.Count;
                foreach (var item in state.Items)
                    SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "cancelled"));
                state.Items.Clear();
                ReleaseLeaseWhenDrainedLocked(state);
            }
        }

        if (removed)
        {
            _logger.LogDebug(
                "Cleared {Count} turn queue item(s) for session {SessionId}.",
                removedCount,
                sessionId);
            PublishChange(state);
        }
    }

    /// <summary>Gets the session's full queue state with item texts (the GET snapshot
    /// shape). Does not resolve the session — callers decide their own typed 404; a
    /// malformed id is still the typed <see cref="FrontendErrors.InvalidRequest" />.</summary>
    public FrontendQueueSnapshot Snapshot(string sessionId)
    {
        return BuildSnapshot(ParseSessionId(sessionId), includeText: true).Snapshot;
    }

    /// <summary>Gets the queue state for a <c>queue.updated</c> frame: item ids only
    /// (clients map ids to cells locally), plus the state version the frame reflects.</summary>
    public (FrontendQueueSnapshot Snapshot, long Version) FrameSnapshot(string sessionId)
    {
        return BuildSnapshot(ParseSessionId(sessionId), includeText: false);
    }

    /// <summary>Waits for the session's next queue mutation, returning the version that
    /// completed the wait. A caller that already observed <paramref name="observedVersion" />
    /// gets a completed task when any newer state exists, so a socket that opens (or
    /// finishes serving a run) after a mutation still receives the current state.</summary>
    public async Task<long> WaitForChangeAsync(
        string sessionId,
        long observedVersion,
        CancellationToken cancellationToken)
    {
        var id = ParseSessionId(sessionId);
        var state = GetOrAdd(id, pin: true);
        try
        {
            Task wait;
            lock (state.Gate)
            {
                if (state.Version > observedVersion) return state.Version;
                wait = state.Signal.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (state.Gate) return state.Version;
        }
        finally
        {
            if (Interlocked.Decrement(ref state.Pins) == 0) Forget(id, emptyOnly: true);
        }
    }

    internal void Forget(AgentSessionId id, bool emptyOnly = false)
    {
        SessionQueue? state;
        lock (_gate) state = Sessions.GetValueOrDefault(id);
        if (state is null) return;
        lock (state.Gate)
        {
            if (!IsIdleLocked(state) || (emptyOnly && state.Outcomes.Count != 0)) return;
            lock (_gate)
            {
                if (Volatile.Read(ref state.Pins) == 0 && ReferenceEquals(Sessions.GetValueOrDefault(id), state))
                    Sessions.Remove(id);
            }
        }
    }

    /// <summary>Waits until the session's worker is gone and no item is pending, running,
    /// or mid-dequeue. Wakes on queue mutations instead of re-reading on a timer, and the
    /// drained-lease transition publishes the final change, so the caller observes a
    /// quiescent queue rather than a sequence of coincidentally empty samples.</summary>
    public async Task WaitUntilIdleAsync(string sessionId, CancellationToken cancellationToken)
    {
        var state = GetOrAdd(ParseSessionId(sessionId));
        while (true)
        {
            long version;
            lock (state.Gate)
            {
                if (IsIdleLocked(state)) return;
                version = state.Version;
            }

            await WaitForChangeAsync(sessionId, version, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsIdleLocked(SessionQueue state) =>
        state.Items.Count == 0 && state.Running is null && state is { DequeueInFlight: false, Worker: null };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            await _disposal.Task.ConfigureAwait(false);
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        SessionQueue[] states;
        lock (_gate)
        {
            states = Sessions.Values.ToArray();
        }

        foreach (var state in states)
        {
            WorkerRun? worker;
            lock (state.Gate)
            {
                worker = state.Worker;
            }

            if (worker is null) continue;

            try
            {
                await worker.Completion.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The worker's own catch paths handle their failures; this observes.
                _logger.LogWarning(exception, "A turn queue worker faulted during disposal.");
            }
            finally
            {
                worker.Cancellation.Dispose();
            }
        }

        lock (_gate)
        {
            foreach (var state in states)
            {
                // A state without a worker must not hold a pin lease either.
                ReleaseLeaseLocked(state);
            }

            Sessions.Clear();
        }

        _lifetime.Dispose();
        _disposal.TrySetResult();
    }

    private void ValidateItemText(string text, AgentSessionId sessionId)
    {
        // Command cells stay client-orchestrated on the turn endpoint; they never queue.
        if (service.IsCommand(text, sessionId))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "Commands are submitted on the turn endpoint, not the queue.");
    }

    /// <summary>Parses one addressed session id into the canonical identifier that keys the
    /// queue state. The frontend accepts every "N" spelling of a session id — hexadecimal
    /// digits are case-insensitive — so keying by the raw route value would let the same
    /// session open a second queue.</summary>
    /// <exception cref="FrontendFailureException">
    ///     <see cref="FrontendErrors.InvalidRequest" /> when the id is not a well-formed
    ///     non-empty identifier, exactly as the other session-addressed routes answer.</exception>
    private static AgentSessionId ParseSessionId(string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "N", out var parsed) || parsed == Guid.Empty)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "The session id is not valid.");

        return new AgentSessionId(parsed);
    }

    private SessionQueue GetOrAdd(AgentSessionId sessionId, bool pin = false)
    {
        lock (_gate)
        {
            if (!Sessions.TryGetValue(sessionId, out var state))
                Sessions[sessionId] = state = new SessionQueue();
            if (pin) Interlocked.Increment(ref state.Pins);
            return state;
        }
    }

    private (FrontendQueueSnapshot Snapshot, long Version) BuildSnapshot(
        AgentSessionId sessionId,
        bool includeText)
    {
        var state = GetOrAdd(sessionId);
        lock (state.Gate)
        {
            var items = state.Items
                .Select(item => includeText
                    ? new FrontendQueueItem(item.Id, item.Submission.Input is null ? item.Submission.Text : null,
                        item.EnqueuedAt, item.Submission.Input)
                    : new FrontendQueueItem(item.Id))
                .ToArray();
            var snapshot = new FrontendQueueSnapshot(
                sessionId.ToString(),
                state.Running is { } running
                    ? new FrontendQueueRunningItem(running.ItemId, running.RunId)
                    : null,
                items,
                Version: state.Version,
                Outcomes: state.Outcomes.ToArray());
            return (snapshot, state.Version);
        }
    }

    /// <summary>Signals one queue mutation. The wake signal is replaced before the
    /// previous one completes, so waiters observe at most one wake per wait and the
    /// full-state snapshot they send can only be newer, never stale.</summary>
    private static void PublishChange(SessionQueue state)
    {
        TaskCompletionSource completed;
        lock (state.Gate)
        {
            state.Version++;
            completed = state.Signal;
            state.Signal = SessionQueue.CreateSignal();
        }

        completed.TrySetResult();
    }

    private void EnsureLeaseLocked(AgentSessionId sessionId, SessionQueue state)
    {
        if (state.Lease is not null) return;

        // Cooperative capacity management (ADR 0025): a session with queued work pins its
        // live registration against LRU eviction. Eviction would be survivable through
        // lazy-resume, but queued work is active interest, so the queue holds one lease
        // while the session has queue work and releases it when the queue drains. The
        // addressed identifier is parsed at the public boundary, so it is non-empty here.
        state.Lease = sessionManager.TryPinSession(sessionId);
    }

    private void ReleaseLeaseLocked(SessionQueue state)
    {
        if (state.Lease is not { } lease) return;

        state.Lease = null;
        lease.Dispose();
    }

    private void ReleaseLeaseWhenDrainedLocked(SessionQueue state)
    {
        if (state.Items.Count == 0 && state.Running is null && !state.DequeueInFlight)
            ReleaseLeaseLocked(state);
    }

    private void EnsureWorkerLocked(AgentSessionId sessionId, SessionQueue state)
    {
        if (state.Worker is not null || _lifetime.IsCancellationRequested) return;

        // The worker task is created under the gate so a concurrent enqueue cannot start a
        // second worker for the same session; Task.Run only schedules, and the worker's
        // first action takes the same gate after this critical section releases.
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var completion = Task.Run(() => RunWorkerAsync(sessionId, state, cancellation));
        state.Worker = new WorkerRun(cancellation, completion);
    }

    /// <summary>Test seam for the queue.updated liveness contract: awaited between the
    /// submission handshake returning and the Running publish, so a test can hold the
    /// dequeue window open deterministically while a client is already serving the
    /// run's frames. Null in production.</summary>
    internal Func<CancellationToken, Task>? RunningPublishGateForTests { get; set; }

    /// <summary>
    ///     One session's serial worker: dequeue the head, submit it through
    ///     <see cref="FrontendSessionService.StartTurnAsync" />, wait for the run to
    ///     settle, repeat until the queue is empty. The run's own frames render its
    ///     outcome (run.completed / run.failed / cancel); the queue only clears the item.
    ///     Exactly one worker runs per session at a time; the next enqueue starts a new
    ///     one after this exits.
    /// </summary>
    private async Task RunWorkerAsync(AgentSessionId sessionId, SessionQueue state, CancellationTokenSource cancellation)
    {
        _logger.LogDebug("Turn queue worker started for session {SessionId}.", sessionId);
        try
        {
            while (true)
            {
                QueuedItem? item = null;
                lock (state.Gate)
                {
                    if (state.Items.Count == 0)
                    {
                        state.Worker = null;
                        ReleaseLeaseWhenDrainedLocked(state);
                    }
                    else
                    {
                        item = state.Items[0];
                        state.Items.RemoveAt(0);
                        state.DequeueInFlight = true;
                        SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "starting"));
                    }
                }

                if (item is null)
                {
                    // The worker-exit transition must publish: a waiter (WaitUntilIdleAsync,
                    // or the change wait behind the events socket) that woke on the per-item
                    // settle publish can observe the still-set Worker, capture that version,
                    // and re-subscribe before the exit above clears it. Without this final
                    // change such a waiter is never woken again — the queue has quiesced, so
                    // no later mutation exists to signal it — and waits out its whole budget
                    // on a quiescent queue. Waiters that subscribe after this publish
                    // short-circuit on the version check.
                    PublishChange(state);
                    return;
                }

                // Dequeue transition: the item left the pending queue. It is not visible
                // again until the submission handshake completes and it becomes running —
                // a DELETE in that window finds neither queued nor running item.
                PublishChange(state);
                _logger.LogDebug(
                    "Turn queue item {ItemId} of session {SessionId} dequeued; the run is starting.",
                    item.Id,
                    sessionId);

                try
                {
                    var runId = await SubmitWithBusyRetryAsync(sessionId, item.Submission, cancellation.Token)
                        .ConfigureAwait(false);
                    if (RunningPublishGateForTests is { } publishGate)
                        await publishGate(cancellation.Token).ConfigureAwait(false);
                    lock (state.Gate)
                    {
                        state.Running = new RunningItem(item.Id, runId);
                        SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "running", runId));
                        state.DequeueInFlight = false;
                    }

                    PublishChange(state);
                    await AwaitRunSettledAsync(runId, cancellation.Token).ConfigureAwait(false);
                    _logger.LogDebug(
                        "Run {RunId} settled; turn queue item {ItemId} of session {SessionId} removed.",
                        runId,
                        item.Id,
                        sessionId);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception failure)
                {
                    var error = failure is FrontendFailureException typed
                        ? new FrontendError(typed.Code, BoundWireMessage(typed.Message))
                        : new FrontendError("queue_item_failed", "The queued turn could not be started.");
                    lock (state.Gate)
                        SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "failed", Error: error));
                    // Expected per-item failure (busy retries exhausted, rejected input,
                    // provider or configuration error): typed, recoverable, and surfaced as
                    // the item's removal in the next frame; the queue keeps draining.
                    _logger.LogWarning(
                        failure,
                        "The turn queue dropped item {ItemId} of session {SessionId}.",
                        item.Id,
                        sessionId);
                }
                finally
                {
                    lock (state.Gate)
                    {
                        if (state.Running is { } running && running.ItemId == item.Id)
                        {
                            SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "completed", running.RunId));
                            state.Running = null;
                        }
                        else if (state.Outcomes.FirstOrDefault(value => value.ItemId == item.Id) is { State: "starting" })
                        {
                            SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "cancelled"));
                        }
                        state.DequeueInFlight = false;

                        ReleaseLeaseWhenDrainedLocked(state);
                    }

                    PublishChange(state);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session shutdown or queue disposal (Phase 1): pending items are dropped and
            // a run already submitted keeps executing through its own run stream.
            DrainLocked(state);
            PublishChange(state);
        }
        catch (Exception failure)
        {
            // Unexpected worker fault: log it, drain the session's queue state, and let
            // the next enqueue start a fresh worker.
            _logger.LogError(failure, "The turn queue worker for session {SessionId} failed.", sessionId);
            DrainLocked(state);
            PublishChange(state);
        }
        finally
        {
            _logger.LogDebug("Turn queue worker stopped for session {SessionId}.", sessionId);
            cancellation.Dispose();
        }
    }

    /// <summary>Bounds a wire failure message, trimming at a UTF-16 character boundary so a
    /// split surrogate pair is never serialized.</summary>
    private static string BoundWireMessage(string message)
    {
        const int limit = 4096;
        if (message.Length <= limit) return message;
        var end = char.IsHighSurrogate(message[limit - 1]) ? limit - 1 : limit;
        return message[..end] + "…";
    }

    private static void SetOutcomeLocked(SessionQueue state, FrontendQueueOutcome outcome)
    {
        var existing = state.Outcomes.FindIndex(value => value.ItemId == outcome.ItemId);
        if (existing >= 0) state.Outcomes[existing] = outcome;
        else state.Outcomes.Add(outcome);
        while (state.Outcomes.Count > OutcomeRetention)
        {
            var expired = state.Outcomes.FindIndex(static value => value.State is "completed" or "failed" or "cancelled");
            if (expired < 0) return;
            state.Outcomes.RemoveAt(expired);
        }
    }

    private void DrainLocked(SessionQueue state)
    {
        lock (state.Gate)
        {
            foreach (var item in state.Items)
                SetOutcomeLocked(state, new FrontendQueueOutcome(item.Id, "cancelled"));
            state.Items.Clear();
            state.Running = null;
            state.DequeueInFlight = false;
            state.Worker = null;
            ReleaseLeaseLocked(state);
        }
    }

    /// <summary>Submits one queued item, waiting out (bounded) and retrying when a direct
    /// <c>POST /turns</c> raced the dequeue and holds the single-run gate.</summary>
    private async Task<string> SubmitWithBusyRetryAsync(
        AgentSessionId sessionId,
        FrontendTurnSubmission submission,
        CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                // The service addresses turns by the wire spelling; the typed identifier
                // renders to that canonical "N" form, so the submission resolves the same
                // session the queue state is keyed by.
                var accepted = await service
                    .StartSubmissionAsync(sessionId.ToString(), submission, cancellationToken)
                    .ConfigureAwait(false);
                return accepted.RunId;
            }
            catch (FrontendFailureException failure) when (
                failure.Code == FrontendErrors.Busy &&
                attempt <= BusyRetryLimit &&
                !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Turn submission for session {SessionId} raced the busy gate on attempt {Attempt} of {MaxRetries}; waiting for the in-flight run.",
                    sessionId,
                    attempt,
                    BusyRetryLimit);
                await WaitForInFlightRunAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Waits (bounded) for the session's in-flight run to settle so the next
    /// submission attempt can acquire the single-run gate. The racing submission
    /// announces its run immediately after reserving the gate, so the latest
    /// announcement is that run; when the latest announcement has already settled, the
    /// next attempt observes a free gate — blocking for a further announcement here
    /// would wait for this worker's own future submission, which cannot happen until
    /// this wait returns.</summary>
    private async Task WaitForInFlightRunAsync(AgentSessionId sessionId, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(BusyWaitBudget);

        if (!service.TryGetLatestRun(sessionId, out var target) || target is null)
        {
            // Nothing has ever been announced on the session, yet the gate is held: the
            // racing submission reserved the gate and announces within moments. Wait for
            // that announcement (a null previous never fast-paths over a later one).
            try
            {
                target = await service
                    .WaitForRunAsync(sessionId, null, budget.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                return; // Budget expired; the retry observes whether the gate is free.
            }
        }

        if (target.Completion.IsCompleted) return;

        try
        {
            await target.Settled.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Budget expired or the queue is shutting down; the retry observes whether
            // the gate is free.
        }
    }

    /// <summary>Waits for one run's terminal boundary. The run's outcome is rendered by
    /// its own frames; the queue only needs the settle signal.</summary>
    private async Task AwaitRunSettledAsync(string runId, CancellationToken cancellationToken)
    {
        // StartTurnAsync registers the run's stream before returning, so the lookup
        // succeeds; a run that already left the bounded registry also already settled.
        if (!service.TryGetRun(runId, out var stream) || stream is null) return;

        try
        {
            // The stream's full settlement — terminal frames published and the
            // presentation scope detached — not just the run's completion: the next
            // submission attaches the session's presentation sink while wiring its run
            // stream, and that attach only succeeds once the previous stream detached.
            await stream.Settled.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Queue shutdown; the item's outcome is carried by its run's own frames.
        }
    }

    /// <summary>One session's queue state: the pending FIFO, the optional running item,
    /// the wake signal and state version, the lazy worker, and the eviction pin lease.
    /// Internal so the worker wakeup tests can read the worker's completion.</summary>
    internal sealed class SessionQueue
    {
        public int Pins;
        public Lock Gate { get; } = new();

        /// <summary>An item has been dequeued but has not yet become Running (the submission
        /// handshake is in flight). In this window the item is in neither Items nor Running,
        /// so the drained-lease check must not fire — releasing the eviction pin here would
        /// leave the session evictable while its run executes, with nothing to re-acquire.</summary>
        public bool DequeueInFlight;

        public List<QueuedItem> Items { get; } = [];

        public List<FrontendQueueOutcome> Outcomes { get; } = [];

        public RunningItem? Running { get; set; }

        /// <summary>Monotonic counter of published mutations; wake waiters compare it.</summary>
        public long Version { get; set; }

        public TaskCompletionSource Signal { get; set; } = CreateSignal();

        public WorkerRun? Worker { get; set; }

        public IDisposable? Lease { get; set; }

        public static TaskCompletionSource CreateSignal()
        {
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal sealed record QueuedItem(string Id, FrontendTurnSubmission Submission, DateTimeOffset EnqueuedAt);

    internal sealed record RunningItem(string ItemId, string RunId);

    internal sealed class WorkerRun(CancellationTokenSource cancellation, Task completion)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public Task Completion { get; } = completion;
    }
}
