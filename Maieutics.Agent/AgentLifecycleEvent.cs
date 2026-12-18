using System.Text.Json;

namespace Maieutics.Agent;

internal sealed record AgentLifecycleEvent(
    string Event,
    Guid SessionId,
    Guid? RunId,
    string? Status = null,
    Guid? CallId = null,
    string? Tool = null,
    JsonElement? Arguments = null,
    JsonElement? Result = null,
    Guid? ChildSessionId = null,
    Guid? ChildRunId = null,
    string? Profile = null,
    string? Trigger = null,
    int? TurnCount = null,
    int? CutoffTurns = null,
    int? RetainedTurns = null,
    int? SummarizedTurns = null,
    int? SummaryCharacters = null,
    JsonElement? Options = null);

internal delegate Task<bool> AgentLifecycleHook(AgentLifecycleEvent notification, CancellationToken cancellationToken);
