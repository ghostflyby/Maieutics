namespace Maieutics.Agent;

internal enum AgentTurnStopAction
{
    Accept,
    Continue
}

internal sealed record AgentTurnStopRequest(
    AgentSessionId SessionId,
    AgentRunId RunId,
    AgentRunKind RunKind,
    int ContinuationAttempt,
    int MaxContinuations,
    string? AssistantText,
    IReadOnlyList<string> ToolsInvoked);

internal sealed record AgentTurnStopDecision(
    AgentTurnStopAction Action,
    string? Feedback = null,
    string? Reason = null)
{
    internal static AgentTurnStopDecision Accept { get; } = new(AgentTurnStopAction.Accept);

    internal static AgentTurnStopDecision Continue(string feedback, string? reason = null) =>
        new(AgentTurnStopAction.Continue, feedback, reason);
}

/// <summary>A null decision accepts the current response.</summary>
internal delegate Task<AgentTurnStopDecision?> AgentTurnStopHook(
    AgentTurnStopRequest request,
    CancellationToken cancellationToken);
