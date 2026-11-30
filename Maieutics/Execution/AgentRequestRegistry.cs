using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Maieutics.Agent;

namespace Maieutics.Execution;

internal sealed class AgentRequestRegistry(TimeProvider? clock = null)
{
    private const int MaximumPending = 128;
    private const int MaximumPerRequester = 4;
    private const int MaximumPerRecipient = 8;
    private const int MaximumHumanAnswerBytes = 64 * 1024;
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly List<Subscription> _subscribers = [];
    private TaskCompletionSource _runChanged = NewSignal();
    private long _sequence;

    internal TimeProvider Clock => _clock;

    internal async Task<AgentRequestOutcome> RequestAsync(
        AgentToolContext caller, string prompt, JsonElement schema, TimeSpan timeout,
        CancellationToken cancellationToken, string kind = "request", string? serverId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recipient = caller.ParentRun is { } parent
            ? new Recipient(null, parent.RunId)
            : new Recipient(caller.SessionId, null);
        Pending pending;
        lock (_gate)
        {
            if (caller.ParentRun?.IsClosing?.Invoke() == true ||
                _pending.Count >= MaximumPending ||
                _pending.Values.Count(item => item.Requester == caller.RunId) >= MaximumPerRequester ||
                _pending.Values.Count(item => item.Recipient == recipient) >= MaximumPerRecipient)
                return new AgentRequestOutcome("cancel");

            var request = new AgentSchemaRequest(
                "request-" + Guid.NewGuid().ToString("N"), prompt, schema.Clone(),
                caller.ParentRun is { } source
                    ? AgentTaskResourceSource.ComposeUri(source.SessionId, caller.RunId)
                    : null, Kind: kind, ServerId: serverId);
            if (caller.ParentRun is { } target &&
                !AgentRequestFunctions.FitsPage(request, target.MaxToolResultBytes))
                return new AgentRequestOutcome("cancel");

            pending = new Pending(
                request, recipient, caller.RunId, checked(++_sequence),
                _clock.GetTimestamp(), timeout, caller.MaxToolResultBytes, cancellationToken, caller.ParentRun?.IsClosing);
            _pending.Add(request.RequestId, pending);
            Publish(pending, resolved: false);
        }

        return await WaitAsync(pending, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<AgentRequestOutcome> RequestHumanAsync(
        AgentSessionId session, AgentRunId? requester, AgentSchemaRequest request, TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<HumanPresentation>> presentLegacy)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Pending pending;
        lock (_gate)
        {
            var recipient = new Recipient(session, null);
            if (_pending.Count >= MaximumPending ||
                _pending.Values.Count(item => item.Recipient == recipient) >= MaximumPerRecipient ||
                (requester is not null && _pending.Values.Count(item => item.Requester == requester) >= MaximumPerRequester))
                return new AgentRequestOutcome("cancel");

            var scoped = _subscribers.Any(subscriber => subscriber.Session == session);
            pending = new Pending(request with { Scoped = scoped }, recipient, requester, checked(++_sequence),
                _clock.GetTimestamp(), timeout, 0, cancellationToken, null);
            _pending.Add(request.RequestId, pending);
            Publish(pending, resolved: false);
        }

        try
        {
            if (pending.Request.Scoped)
                return await WaitAsync(pending, cancellationToken).ConfigureAwait(false);

            using var expiry = new CancellationTokenSource(timeout, _clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
            var presentation = await presentLegacy(budget.Token).ConfigureAwait(false);
            await using var form = presentation.Form;
            return presentation.Published
                ? await WaitAsync(pending, budget.Token).ConfigureAwait(false)
                : new AgentRequestOutcome("cancel");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Cancel(pending);
        }
        finally
        {
            Cancel(pending);
        }
    }

    internal bool IsPendingLegacy(string id)
    {
        lock (_gate)
            return _pending.TryGetValue(id, out var pending) && !pending.Request.Scoped && IsOpen(pending);
    }

    internal bool AnswerLegacy(string id, string? action, string value)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var pending) || pending.Request.Scoped || !IsOpen(pending))
                return false;
            CompleteHumanAnswer(pending, action, value);
            return true;
        }
    }

    private async Task<AgentRequestOutcome> WaitAsync(Pending pending, CancellationToken cancellationToken)
    {
        var remaining = pending.Timeout - _clock.GetElapsedTime(pending.StartedAt);
        if (remaining <= TimeSpan.Zero) return Cancel(pending);

        try
        {
            return await pending.Completion.Task.WaitAsync(remaining, _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Cancel(pending);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Cancel(pending);
            throw;
        }
    }

    internal (long? ReadyAt, Task Changed) Observe(AgentRunId recipient)
    {
        lock (_gate)
            return (_pending.Values.Where(item => item.Recipient.Run == recipient && IsOpen(item))
                .Select(item => (long?)item.StartedAt).Min(), _runChanged.Task);
    }

    internal (long Sequence, AgentSchemaRequest Request)[] List(AgentRunId recipient, long after)
    {
        lock (_gate)
            return _pending.Values
                .Where(item => item.Recipient.Run == recipient && item.Sequence > after && IsOpen(item))
                .OrderBy(item => item.Sequence)
                .Select(item => (item.Sequence, item.Request))
                .ToArray();
    }

    internal string? AnswerRun(AgentRunId recipient, string id, string action, JsonElement? value) =>
        Answer(new Recipient(null, recipient), id, action, value);

    internal string? AnswerSession(AgentSessionId recipient, string id, string? action, string? value)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(id, out var pending) && pending.Recipient.Session is not null && pending.Request.Kind != "request")
            {
                if (!pending.Request.Scoped || !IsOpen(pending)) return "request_not_pending";
                if (pending.Recipient.Session != recipient) return "not_recipient";
                return CompleteHumanAnswer(pending, action, value) ? null : "invalid_request_answer";
            }
        }

        JsonElement? parsed = null;
        if (action == "accept" && value is { } text && Encoding.UTF8.GetByteCount(text) <= AgentRequestSchema.MaxValueBytes)
        {
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4 });
                parsed = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // The registry checks the recipient before reporting an invalid answer.
            }
        }

        return Answer(new Recipient(recipient, null), id, action, parsed,
            action != "accept" && value != "");
    }

    private bool CompleteHumanAnswer(Pending pending, string? action, string? value)
    {
        if (value is null || Encoding.UTF8.GetByteCount(value) > MaximumHumanAnswerBytes)
        {
            Settle(pending, new AgentRequestOutcome("cancel"));
            return false;
        }

        Settle(pending, new AgentRequestOutcome(action ?? "", RawValue: value));
        return true;
    }

    private string? Answer(Recipient recipient, string id, string? action, JsonElement? value, bool invalid = false)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var pending))
                return "request_not_pending";
            if (!IsOpen(pending))
            {
                Settle(pending, new AgentRequestOutcome("cancel"));
                return "request_not_pending";
            }

            if (pending.Recipient != recipient)
                return "not_recipient";
            if (invalid)
                return "invalid_request_answer";
            switch (action)
            {
                case "accept" when value is { } accepted && pending.Request.Schema is { } schema && AgentRequestSchema.Accepts(schema, accepted):
                    var outcome = new AgentRequestOutcome(action, accepted.Clone());
                    if (!AgentRequestFunctions.FitsOutcome(outcome, pending.ResultBudget))
                        return "invalid_request_answer";
                    Settle(pending, outcome);
                    return null;
                case "decline" or "cancel" when value is null:
                    Settle(pending, new AgentRequestOutcome(action));
                    return null;
                default:
                    return "invalid_request_answer";
            }
        }
    }

    internal Subscription Subscribe(AgentSessionId session)
    {
        lock (_gate)
        {
            var subscription = new Subscription(this, session, _pending.Values
                .Where(item => item.Recipient.Session == session && item.Request.Scoped && IsOpen(item))
                .OrderBy(item => item.Sequence)
                .Select(item => item.Request).ToArray());
            _subscribers.Add(subscription);
            return subscription;
        }
    }

    private AgentRequestOutcome Cancel(Pending pending)
    {
        lock (_gate)
        {
            if (_pending.ContainsKey(pending.Request.RequestId))
                Settle(pending, new AgentRequestOutcome("cancel"));
            return pending.Completion.Task.GetAwaiter().GetResult();
        }
    }

    private void Settle(Pending pending, AgentRequestOutcome outcome)
    {
        _pending.Remove(pending.Request.RequestId);
        pending.Completion.SetResult(outcome);
        Publish(pending, resolved: true);
    }

    private void Publish(Pending pending, bool resolved)
    {
        if (pending.Recipient.Run is not null)
        {
            var signal = _runChanged;
            _runChanged = NewSignal();
            signal.SetResult();
        }

        if (pending.Recipient.Session is not { } session || !pending.Request.Scoped) return;
        var change = new Change(pending.Request.RequestId, resolved ? null : pending.Request);
        foreach (var subscriber in _subscribers)
        {
            if (subscriber.Session == session && !subscriber.Changes.Writer.TryWrite(change))
                subscriber.Changes.Writer.TryComplete(new InvalidOperationException("Input request stream backpressure."));
        }
    }

    private bool IsOpen(Pending pending) =>
        !pending.Cancellation.IsCancellationRequested &&
        pending.RecipientClosing?.Invoke() != true &&
        _clock.GetElapsedTime(pending.StartedAt) < pending.Timeout;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly record struct Recipient(AgentSessionId? Session, AgentRunId? Run);

    private sealed record Pending(
        AgentSchemaRequest Request, Recipient Recipient, AgentRunId? Requester, long Sequence,
        long StartedAt, TimeSpan Timeout, int ResultBudget, CancellationToken Cancellation, Func<bool>? RecipientClosing)
    {
        internal TaskCompletionSource<AgentRequestOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Subscription(
        AgentRequestRegistry owner, AgentSessionId session, AgentSchemaRequest[] snapshot) : IDisposable
    {
        internal AgentSessionId Session { get; } = session;
        internal AgentSchemaRequest[] Snapshot { get; } = snapshot;
        internal Channel<Change> Changes { get; } = Channel.CreateBounded<Change>(32);

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._subscribers.Remove(this);
                Changes.Writer.TryComplete();
            }
        }
    }

    internal sealed record Change(string RequestId, AgentSchemaRequest? Request);
}

internal sealed record AgentSchemaRequest(
    string RequestId, string Prompt, JsonElement? Schema, string? SourceTaskUri,
    string Kind = "request", string? ServerId = null, bool Password = false,
    string? Tool = null, string? Reason = null, bool? AllowAlways = null,
    [property: JsonIgnore] bool Scoped = true);

internal sealed record AgentRequestOutcome(
    string Outcome, JsonElement? Value = null, [property: JsonIgnore] string? RawValue = null);

internal sealed record HumanPresentation(bool Published, IAsyncDisposable? Form = null);
