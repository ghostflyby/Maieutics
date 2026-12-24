using System.Text.Json;
using Maieutics.Agent;
using Maieutics.DenoRepl;

namespace Maieutics.Frontend;

/// <summary>
///     Routes Deno REPL rich output into a frontend run's event stream while that run is
///     live. Shapes the same surface the retired Jupyter router offered so the REPL tool finds exactly
///     one active sink per session regardless of which frontend owns the run; REPL display
///     frames use display-id tracking (the retired Jupyter path rendered the same tracking onto iopub).
/// </summary>
internal sealed class FrontendDenoReplPresentationRouter : IDenoReplPresentationRouter
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, RunState> _runs = [];

    public async ValueTask<IDenoReplPresentationSink> WaitForCallAsync(
        AgentSessionId sessionId,
        AgentToolCallId callId,
        CancellationToken cancellationToken)
    {
        Task<IDenoReplPresentationSink> task;
        lock (_gate)
        {
            if (!_runs.TryGetValue(sessionId, out var state)) throw PresentationUnavailable();

            if (state.OpenedCalls.Contains(callId)) return state.Sink;

            if (!state.Waiters.TryGetValue(callId, out var waiter))
            {
                waiter = new TaskCompletionSource<IDenoReplPresentationSink>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                state.Waiters.Add(callId, waiter);
            }

            task = waiter.Task;
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Delivers a frontend stdin answer to whichever attached sink holds the
    /// pending request. Request ids are unique per sink, so at most one sink matches;
    /// an unknown or already-answered id returns false.</summary>
    internal bool TryCompleteInput(string requestId, string value)
    {
        FrontendDenoReplPresentationSink[] sinks;
        lock (_gate)
        {
            sinks = _runs.Values.Select(state => state.Sink).ToArray();
        }

        foreach (var sink in sinks)
        {
            if (sink.IsActive && sink.TryCompleteInput(requestId, value)) return true;
        }

        return false;
    }

    internal FrontendPresentationScope Attach(AgentSessionId sessionId, IFrontendPresentationTarget target)
    {
        var state = new RunState(new FrontendDenoReplPresentationSink(target));
        lock (_gate)
        {
            if (!_runs.TryAdd(sessionId, state))
                throw new InvalidOperationException(
                    "A frontend presentation sink is already attached to this Agent session.");
        }

        return new FrontendPresentationScope(this, sessionId, state);
    }

    internal void OpenCall(AgentSessionId sessionId, AgentToolCallId callId)
    {
        TaskCompletionSource<IDenoReplPresentationSink>? waiter;
        IDenoReplPresentationSink? sink;
        lock (_gate)
        {
            if (!_runs.TryGetValue(sessionId, out var state)) return;

            state.OpenedCalls.Add(callId);
            state.Waiters.Remove(callId, out waiter);
            sink = state.Sink;
        }

        waiter?.TrySetResult(sink);
    }

    private async ValueTask DetachAsync(AgentSessionId sessionId, RunState expected)
    {
        TaskCompletionSource<IDenoReplPresentationSink>[] waiters;
        lock (_gate)
        {
            if (!_runs.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, expected)) return;

            _runs.Remove(sessionId);
            waiters = current.Waiters.Values.ToArray();
            current.Waiters.Clear();
            current.OpenedCalls.Clear();
        }

        foreach (var waiter in waiters) waiter.TrySetException(PresentationUnavailable());

        await expected.Sink.DeactivateAsync().ConfigureAwait(false);
    }

    private static AgentToolException PresentationUnavailable()
    {
        return new AgentToolException(
            "repl_presentation_unavailable",
            "The active Agent run does not have a frontend presentation sink.");
    }

    internal sealed class RunState(FrontendDenoReplPresentationSink sink)
    {
        internal FrontendDenoReplPresentationSink Sink { get; } = sink;

        internal HashSet<AgentToolCallId> OpenedCalls { get; } = [];

        internal Dictionary<AgentToolCallId, TaskCompletionSource<IDenoReplPresentationSink>> Waiters { get; } = [];
    }

    internal sealed class FrontendPresentationScope(
        FrontendDenoReplPresentationRouter owner,
        AgentSessionId sessionId,
        RunState state) : IAsyncDisposable
    {
        private int _disposeState;

        internal IDenoReplPresentationSink Sink => state.Sink;

        public ValueTask DisposeAsync()
        {
            return Interlocked.Exchange(ref _disposeState, 1) == 0
                ? owner.DetachAsync(sessionId, state)
                : ValueTask.CompletedTask;
        }
    }
}

/// <summary>A target that accepts REPL presentation frames.</summary>
internal interface IFrontendPresentationTarget
{
    void PublishPresentation(string type, string? displayId, JsonElement data, CancellationToken cancellationToken);
}

/// <summary>Writes REPL presentation calls into the owning run's event stream.</summary>
internal sealed class FrontendDenoReplPresentationSink(IFrontendPresentationTarget target) : IDenoReplPresentationSink
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly Dictionary<string, TaskCompletionSource<string>> _pendingInputs =
        new(StringComparer.Ordinal);

    // Input answers arrive on the session-less /v1/agent/inputs/{requestId} route, so ids
    // must be unique across every live sink (multi-active sessions can each hold a pending
    // REPL stdin prompt); a per-sink unique prefix keeps the route unambiguous.
    private readonly string _inputPrefix = $"input-{Guid.NewGuid():N}";
    private int _inputSequence;
    private int _active = 1;

    internal bool IsActive => Volatile.Read(ref _active) != 0;

    public ValueTask DisplayAsync(
        ReplDisplayBundle data,
        IReadOnlyDictionary<string, JsonElement> metadata,
        CancellationToken cancellationToken)
    {
        return PublishAsync("repl.display", null, data, cancellationToken);
    }

    public ValueTask<ReplDisplayId> DisplayTrackedAsync(
        ReplDisplayBundle data,
        ReplDisplayId displayId,
        IReadOnlyDictionary<string, JsonElement> metadata,
        CancellationToken cancellationToken)
    {
        return PublishTrackedAsync("repl.display", displayId, data, cancellationToken);
    }

    public async ValueTask UpdateDisplayAsync(
        ReplDisplayId displayId,
        ReplDisplayBundle data,
        IReadOnlyDictionary<string, JsonElement> metadata,
        CancellationToken cancellationToken)
    {
        await PublishTrackedAsync("repl.updateDisplay", displayId, data, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask ClearOutputAsync(bool wait, CancellationToken cancellationToken)
    {
        return PublishAsync("repl.clear", null, ReplDisplayBundle.Empty, cancellationToken);
    }

    public ValueTask WriteStderrAsync(string text, CancellationToken cancellationToken)
    {
        return PublishAsync(
            "repl.display",
            null,
            ReplDisplayBundle.FromText(text),
            cancellationToken);
    }

    public ValueTask PublishErrorAsync(
        string name,
        string value,
        IReadOnlyList<string> traceback,
        CancellationToken cancellationToken)
    {
        return PublishAsync(
            "repl.error",
            null,
            new ReplDisplayBundle(new Dictionary<string, JsonElement>
            {
                ["text/plain"] = JsonSerializer.SerializeToElement(
                    $"{name}: {value}",
                    ReplJsonContext.Default.String)
            }),
            cancellationToken);
    }

    /// <summary>Publishes an <c>input.request</c> frame and waits for the frontend's answer
    /// (delivered through <see cref="TryCompleteInput" />). The wait honours the caller's
    /// cancellation; deactivating the sink fails every outstanding request.</summary>
    public async Task<string> RequestInputAsync(
        string prompt,
        bool password,
        CancellationToken cancellationToken)
    {
        string requestId;
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The gate is the sink's one semaphore: every guarded section is synchronous, so the
        // acquire/release pairs below exclude the async publishers without monitor semantics.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActive) throw CreateInactive();
            requestId = $"{_inputPrefix}-{++_inputSequence}";
            _pendingInputs[requestId] = completion;
        }
        finally
        {
            _gate.Release();
        }

        target.PublishPresentation(
            "input.request",
            null,
            JsonSerializer.SerializeToElement(
                new FrontendInputRequest(requestId, prompt, password),
                FrontendEventJsonContext.Default.FrontendInputRequest),
            cancellationToken);

        try
        {
            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _pendingInputs.Remove(requestId);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <inheritdoc />
    public bool TryCompleteInput(string requestId, string value)
    {
        TaskCompletionSource<string>? completion;
        _gate.Wait();
        try
        {
            _pendingInputs.TryGetValue(requestId, out completion);
            _pendingInputs.Remove(requestId);
        }
        finally
        {
            _gate.Release();
        }

        return completion is not null && completion.TrySetResult(value);
    }

    private static OperationCanceledException CreateInactive()
    {
        return new OperationCanceledException("The frontend presentation sink is no longer active.");
    }

    internal async ValueTask DeactivateAsync()
    {
        if (Interlocked.Exchange(ref _active, 0) == 0) return;

        List<TaskCompletionSource<string>> pending;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            pending = _pendingInputs.Values.ToList();
            _pendingInputs.Clear();
        }
        finally
        {
            _gate.Release();
        }

        var cancelled = new OperationCanceledException("The frontend presentation sink is no longer active.");
        foreach (var completion in pending) completion.TrySetException(cancelled);

        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    private async ValueTask PublishAsync(
        string type,
        ReplDisplayId? displayId,
        ReplDisplayBundle data,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActive) throw new OperationCanceledException("The frontend presentation sink is no longer active.");

            target.PublishPresentation(
                type,
                displayId?.Value,
                JsonSerializer.SerializeToElement(
                    StripBinaryMimes(data.Data),
                    FrontendEventJsonContext.Default.IReadOnlyDictionaryStringJsonElement),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<ReplDisplayId> PublishTrackedAsync(
        string type,
        ReplDisplayId displayId,
        ReplDisplayBundle data,
        CancellationToken cancellationToken)
    {
        await PublishAsync(type, displayId, data, cancellationToken).ConfigureAwait(false);
        return displayId;
    }

    /// <summary>Drops binary mime values that are not object references: the frontend wire
    /// never carries binary as base64 text (invariant 26), and binary payloads only ever
    /// travel as immutable content-addressed object URLs. Object references and all
    /// non-binary mimes pass through verbatim.</summary>
    private static IReadOnlyDictionary<string, JsonElement> StripBinaryMimes(
        IReadOnlyDictionary<string, JsonElement> data)
    {
        var hasBinary = data.Any(static entry => IsBinaryMime(entry.Key));
        if (!hasBinary) return data;

        var filtered = new Dictionary<string, JsonElement>(data.Count, StringComparer.Ordinal);
        foreach (var (mime, value) in data)
        {
            if (IsBinaryMime(mime) && value.ValueKind != JsonValueKind.Object) continue;

            filtered[mime] = value.Clone();
        }

        return filtered;
    }

    private static bool IsBinaryMime(string mime)
    {
        return mime.StartsWith("image/", StringComparison.Ordinal) ||
               mime.StartsWith("video/", StringComparison.Ordinal) ||
               mime.StartsWith("audio/", StringComparison.Ordinal) ||
               string.Equals(mime, "application/pdf", StringComparison.Ordinal);
    }
}
