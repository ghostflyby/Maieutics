namespace Maieutics.Agent;

/// <summary>The monotonic policy outcome a pre-invoke hook returns for one tool call.</summary>
internal enum AgentToolPreInvokeAction
{
    /// <summary>The hook permits the call to continue to the approval policy.</summary>
    Allow,

    /// <summary>The hook rejects the call before any approval prompt.</summary>
    Deny,

    /// <summary>The call must be presented for interactive approval regardless of policy or memory.</summary>
    RequireApproval
}

/// <summary>The policy decision one pre-invoke hook aggregate produces.</summary>
internal sealed record AgentToolPreInvokeDecision(AgentToolPreInvokeAction Action, string? Reason = null)
{
    internal static AgentToolPreInvokeDecision Allow { get; } = new(AgentToolPreInvokeAction.Allow);

    internal static AgentToolPreInvokeDecision Deny(string? reason = null) =>
        new(AgentToolPreInvokeAction.Deny, reason);

    internal static AgentToolPreInvokeDecision RequireApproval(string? reason = null) =>
        new(AgentToolPreInvokeAction.RequireApproval, reason);
}

/// <summary>Evaluates approved tool-policy hooks before the approval gate runs.</summary>
internal delegate Task<AgentToolPreInvokeDecision> AgentToolPreInvokeHook(
    AgentLifecycleEvent notification,
    CancellationToken cancellationToken);
