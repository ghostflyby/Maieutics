namespace Maieutics.Agent;

/// <summary>The host-neutral inputs to one history-compaction instruction composition.</summary>
internal sealed record AgentCompactionComposeRequest(
    AgentSessionId SessionId,
    string Trigger,
    int TurnCount,
    int CutoffTurns,
    int RetainedTurns,
    int MaxSummaryCharacters,
    int CompactionInputCharacters);
