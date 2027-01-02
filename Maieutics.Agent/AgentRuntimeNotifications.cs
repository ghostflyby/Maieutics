using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>The revision is a bounded, non-secret checkpoint for private transcript replay.
/// Text is visible to both the model and the user.</summary>
internal sealed record AgentRuntimeState(string Revision, string Text);

/// <summary>Samples one host-owned state at a model request boundary. A null result leaves
/// the prior state unchanged. A source must report withdrawal as an explicit state.</summary>
internal interface IAgentRuntimeStateSource
{
    string Name { get; }
    AgentRuntimeState? Capture(AgentSessionId sessionId, string? previousRevision);
}

internal sealed record AgentRuntimeNotification(AgentRunId RunId, long Sequence, string Text, int TranscriptIndex)
    : AgentEvent(RunId, Sequence);

/// <summary>Run-local projection of host changes as ordered user messages. The replayed
/// transcript owns the checkpoints, so a rolled-back turn cannot consume an update.</summary>
internal sealed class AgentRuntimeNotifications
{
    internal const string SourceProperty = "maieutics.runtimeSource";
    private const string RevisionProperty = "maieutics.runtimeRevision";
    private readonly AgentSessionId _sessionId;
    private readonly IReadOnlyList<IAgentRuntimeStateSource> _sources;
    private readonly Func<ChatMessage, CancellationToken, ValueTask> _append;
    private readonly Dictionary<string, string> _revisions = new(StringComparer.Ordinal);
    private readonly List<(int Position, ChatMessage Message)> _insertions = [];

    internal AgentRuntimeNotifications(AgentSessionId sessionId, IReadOnlyList<IAgentRuntimeStateSource> sources,
        IReadOnlyList<ChatMessage> history, Func<ChatMessage, CancellationToken, ValueTask> append)
    {
        _sessionId = sessionId;
        _sources = sources;
        _append = append;
        foreach (var message in history)
            if (SourceOf(message) is { } name &&
                AgentTranscriptCodec.TryReadString(message, RevisionProperty) is { } revision)
                _revisions[name] = revision;
    }

    internal static string? SourceOf(ChatMessage message) => message.Role == ChatRole.User
        ? AgentTranscriptCodec.TryReadString(message, SourceProperty) : null;

    internal void ResetInsertions() => _insertions.Clear();

    internal async ValueTask<IReadOnlyList<ChatMessage>> PrepareAsync(
        IReadOnlyList<ChatMessage> request, CancellationToken cancellationToken)
    {
        foreach (var source in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = _revisions.GetValueOrDefault(source.Name);
            var state = Capture(source, previous, cancellationToken);
            if (state is null || state.Revision == previous) continue;
            var message = new ChatMessage(ChatRole.User, $"[Runtime notification: {source.Name}]\n{state.Text}")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [SourceProperty] = source.Name,
                    [RevisionProperty] = state.Revision
                }
            };
            await _append(message, cancellationToken).ConfigureAwait(false);
            _revisions[source.Name] = state.Revision;
            _insertions.Add((request.Count, message));
        }

        // FunctionInvokingChatClient retains its own messages between tool batches. Reinsert
        // earlier notices at their original boundaries without modifying the caller's list.
        if (_insertions.Count == 0 && _revisions.Count == 0) return request;
        var result = new List<ChatMessage>(request.Count + _insertions.Count);
        var index = 0;
        foreach (var (position, message) in _insertions)
        {
            while (index < position) Add(request[index++]);
            Add(message);
        }
        while (index < request.Count) Add(request[index++]);
        return result;

        void Add(ChatMessage item)
        {
            // Private revision metadata is never sent to a provider.
            result.Add(SourceOf(item) is null ? item : new ChatMessage(ChatRole.User, item.Text));
        }
    }

    private AgentRuntimeState? Capture(IAgentRuntimeStateSource source, string? previous, CancellationToken cancellationToken)
    {
        // An empty checkpoint marks a failed sample. Resample from scratch on recovery.
        try
        {
            var state = source.Capture(_sessionId, previous == string.Empty ? null : previous);
            if (state is not null && (state.Revision.Length is 0 or > 1024 || state.Text.Length is 0 or > 4096))
                throw new InvalidOperationException("Invalid runtime notification length.");
            return state;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("Runtime state source {0} failed ({1}).",
                source.Name, exception.GetType().Name);
            return new AgentRuntimeState(string.Empty, "Current state unavailable. Disregard earlier state from this source.");
        }
    }
}
