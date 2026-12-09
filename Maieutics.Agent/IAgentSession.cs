namespace Maieutics.Agent;

/// <summary>Owns authoritative conversation state and starts Agent runs.</summary>
public interface IAgentSession
{
    /// <summary>Gets the session identifier.</summary>
    AgentSessionId Id { get; }

    /// <summary>Gets whether a mutating run is currently in flight (the session is
    /// reserved until it reaches a terminal state).</summary>
    bool IsRunInProgress { get; }

    /// <summary>Starts a run and reserves the session before returning.</summary>
    Task<IAgentRun> StartTurnAsync(
        AgentTurn turn,
        CancellationToken cancellationToken = default);

    /// <summary>Gets an immutable snapshot of committed history.</summary>
    AgentTranscript GetTranscriptSnapshot();

    /// <summary>Estimates the replayed history's token usage against one context window.</summary>
    /// <param name="capacityTokens">The active model profile's context window, or
    /// <see langword="null" /> when it declares none.</param>
    /// <returns>The estimated usage of the canonical history.</returns>
    AgentContextUsage GetContextUsage(long? capacityTokens);

    /// <summary>Replaces the older complete turns with one durable summary turn while keeping
    /// the raw turns in the transcript store. The session must have no run in flight.</summary>
    /// <param name="trigger">A short label describing what started the compaction; it travels
    /// on the emitted <see cref="AgentHistoryCompacted" /> event.</param>
    /// <param name="cancellationToken">Abandons the summarization without changing history.</param>
    /// <returns>The compaction outcome; zero summarized turns means there was nothing eligible.</returns>
    /// <exception cref="AgentTurnInProgressException">A mutating run is active.</exception>
    Task<AgentCompactionResult> CompactHistoryAsync(
        string trigger,
        CancellationToken cancellationToken = default);

    /// <summary>Subscribes a history observer until the returned handle is disposed.</summary>
    /// <param name="observer">The observer receiving typed history notifications.</param>
    /// <returns>A handle that unsubscribes the observer.</returns>
    IDisposable SubscribeHistory(IAgentHistoryObserver observer);
}
