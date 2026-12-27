using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Identifies the role one run plays in a conversation tree.</summary>
internal enum AgentRunKind
{
    /// <summary>A conversation's outermost run.</summary>
    Root,

    /// <summary>A child run spawned by and awaited inside a parent run.</summary>
    Child,

    /// <summary>A session-scoped child run without an owning parent run.</summary>
    Detached
}

/// <summary>The immutable per-run context handed to a host's system-instruction composer.</summary>
internal sealed record AgentPromptComposeRequest(
    AgentSessionId SessionId,
    AgentRunKind RunKind,
    IReadOnlyList<AIFunction> Tools,
    AgentModelCapabilities Capabilities,
    AgentOutputTarget? OutputTarget,
    string? TaskInstructions)
{
    /// <summary>Raw text inputs submitted for the turn, forwarded to host prompt orchestration.</summary>
    internal IReadOnlyList<string> InputTexts { get; init; } = [];
}
