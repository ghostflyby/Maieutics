namespace Maieutics.Agent;

/// <summary>Estimates how much of the model's context window the committed history occupies.</summary>
/// <param name="UsedTokens">The estimated tokens of the history that would be replayed to the
/// provider on the next request.</param>
/// <param name="CapacityTokens">The configured context window of the active model profile, or
/// <see langword="null" /> when the profile declares none.</param>
/// <param name="RetainedTurns">The number of complete turns retained in the canonical history.</param>
public sealed record AgentContextUsage(long UsedTokens, long? CapacityTokens, int RetainedTurns)
{
    /// <summary>Gets the fraction of the context window in use, or <see langword="null" />
    /// when the profile declares no capacity. The value can exceed one.</summary>
    public double? Ratio =>
        CapacityTokens is > 0 ? (double)UsedTokens / CapacityTokens.Value : null;
}

/// <summary>Reports the outcome of one explicit history compaction.</summary>
/// <param name="SummarizedTurns">The number of older turns replaced by the summary turn.</param>
/// <param name="RetainedTurns">The number of turns kept in the replayed history, including the
/// summary turn itself.</param>
/// <param name="SummaryCharacters">The character length of the generated summary.</param>
/// <param name="Trigger">The caller-supplied label describing what started the compaction.</param>
public sealed record AgentCompactionResult(
    int SummarizedTurns,
    int RetainedTurns,
    int SummaryCharacters,
    string Trigger);

/// <summary>One typed notification about the canonical history's retention or compaction.</summary>
public abstract record AgentHistoryEvent
{
    /// <summary>Initializes a history notification.</summary>
    protected AgentHistoryEvent(AgentSessionId sessionId, long version)
    {
        if (sessionId.Value == Guid.Empty)
            throw new ArgumentException("Agent session identifiers cannot be empty.", nameof(sessionId));

        ArgumentOutOfRangeException.ThrowIfNegative(version);
        SessionId = sessionId;
        Version = version;
    }

    /// <summary>Gets the session whose history changed.</summary>
    public AgentSessionId SessionId { get; }

    /// <summary>Gets the canonical transcript version after the change.</summary>
    public long Version { get; }
}

/// <summary>Older turns were replaced by one durable summary turn. The raw turns remain in
/// the transcript store for audit and export.</summary>
public sealed record AgentHistoryCompacted(
    AgentSessionId SessionId,
    long Version,
    int SummarizedTurns,
    int RetainedTurns,
    int SummaryCharacters,
    string Trigger) : AgentHistoryEvent(SessionId, Version);

/// <summary>Turns were removed from the replayed history by the retention limits.</summary>
/// <param name="Reason">A stable label: <c>evicted</c> when committed turns were dropped from
/// the canonical state, <c>replay</c> when the current request replays only a suffix.</param>
public sealed record AgentHistoryTrimmed(
    AgentSessionId SessionId,
    long Version,
    int RemovedTurns,
    int RetainedTurns,
    string Reason) : AgentHistoryEvent(SessionId, Version);

/// <summary>Receives typed history notifications. Implementations run synchronously on the
/// committing thread and must not throw or block; a failure is ignored so it cannot roll back
/// a committed turn or abort a running turn.</summary>
public interface IAgentHistoryObserver
{
    /// <summary>Handles one history notification.</summary>
    /// <param name="historyEvent">The typed notification.</param>
    void OnHistoryEvent(AgentHistoryEvent historyEvent);
}
