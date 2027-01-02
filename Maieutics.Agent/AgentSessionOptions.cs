using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Configures Agent session limits and instructions.</summary>
public sealed record AgentSessionOptions
{
    /// <summary>Gets the system instructions sent with every model invocation.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Gets additional immutable system instruction messages. Each item is sent as
    /// its own native system message, after the base instructions, and never enters history.</summary>
    public ImmutableArray<string> SystemInstructions { get; init; } = [];

    /// <summary>Gets the aggregate UTF-16 character limit for system instructions.</summary>
    public int MaxInstructionCharacters { get; init; } = 65_536;

    internal Func<AgentPromptComposeRequest, CancellationToken, Task<ImmutableArray<string>>>? ComposeInstructions { get; init; }

    internal ImmutableArray<IAgentRuntimeStateSource> RuntimeStateSources { get; init; } = [];

    internal AgentLifecycleHook? Lifecycle { get; init; }
    internal AgentToolPreInvokeHook? ToolPreInvoke { get; init; }
    internal AgentTurnStopHook? TurnStop { get; init; }
    internal AgentToolPostInvokeTransformHook? ToolPostInvokeTransform { get; init; }
    internal AgentToolPresentationHook? ToolPresentation { get; init; }
    internal bool ToolPresentationsEnabled { get; init; } = true;
    internal int MaxToolPresentationBytes { get; init; } = 131_072;
    internal Func<AgentCompactionComposeRequest, CancellationToken, Task<string>>? ComposeCompactionInstructions { get; init; }
    internal AIFunction? SessionTitleTool { get; init; }

    /// <summary>The task instructions of a child or detached run, composed into the run's
    /// system instructions by the host prompt orchestrator or, without one, appended by the
    /// session directly.</summary>
    internal string? TaskInstructions { get; init; }

    /// <summary>Gets the maximum number of complete turns retained in committed history.</summary>
    public int MaxRetainedTurns { get; init; } = 50;

    /// <summary>Gets the maximum number of UTF-8 JSON bytes retained in committed history.</summary>
    public int MaxHistoryBytes { get; init; } = 400_000;

    /// <summary>Gets the estimated context-window fraction at which a run compacts older
    /// history before its first model request. Zero disables automatic compaction.</summary>
    public double AutoCompactionThreshold { get; init; } = 0.8;

    /// <summary>Gets how many of the most recent complete turns automatic and explicit
    /// compaction keep verbatim after the durable summary turn.</summary>
    public int CompactionRetainTurns { get; init; } = 4;

    /// <summary>Gets the maximum UTF-16 character length of one generated history summary.</summary>
    public int CompactionMaxSummaryCharacters { get; init; } = 8_000;

    /// <summary>Gets the maximum UTF-16 character length of the rendered older-turn transcript
    /// sent to the model for summarization.</summary>
    public int CompactionInputCharacters { get; init; } = 48_000;

    /// <summary>Gets the maximum number of UTF-16 characters accepted in one input.</summary>
    public int MaxInputCharacters { get; init; } = 32_000;

    /// <summary>Gets the maximum number of UTF-16 characters accepted in answer text and displayable summaries per turn.</summary>
    public int MaxResponseCharacters { get; init; } = 64_000;

    /// <summary>Gets the maximum number of model round trips in one turn.</summary>
    public int MaxModelIterationsPerTurn { get; init; } = 24;

    /// <summary>Gets the maximum number of TurnStop verification continuations within one turn.</summary>
    public int MaxTurnStopContinuations { get; init; } = 2;

    /// <summary>Gets the maximum wall-clock duration of one turn, or zero when unlimited.</summary>
    public TimeSpan MaxTurnDuration { get; init; } = TimeSpan.Zero;

    /// <summary>Gets the maximum number of tool calls in one turn.</summary>
    public int MaxToolCallsPerTurn { get; init; } = 48;

    /// <summary>Gets the maximum UTF-8 encoded argument size for one tool call.</summary>
    public int MaxToolArgumentsBytes { get; init; } = 65_536;

    /// <summary>Gets the maximum UTF-8 encoded result envelope size for one tool call. Larger
    /// successful results are stored in the object store and replaced by a truncated preview
    /// envelope; when no object store is configured, exceeding this limit fails the tool.</summary>
    public int MaxToolResultBytes { get; init; } = 262_144;

    /// <summary>Gets the maximum number of progress events emitted by one tool call.</summary>
    public int MaxToolProgressEventsPerCall { get; init; } = 256;

    /// <summary>Gets the maximum number of provider-side (hosted) built-in tool calls one
    /// turn may perform, or null when no endpoint limit is configured. Providers with wire
    /// limits also receive a request ceiling. The turn counts observed calls across iterations.</summary>
    public int? MaxBuiltinToolCalls { get; init; }

    /// <summary>Gets the capacity of each run's bounded event stream.</summary>
    public int EventBufferCapacity { get; init; } = 128;

    /// <summary>Gets the subagent spawning configuration for this session's runs, or null when
    /// runs of this session cannot spawn child runs. The configuration travels with the run
    /// profile, so a spawned child carries a depth-reduced copy.</summary>
    public AgentSubagentOptions? Subagents { get; init; }

    /// <summary>Gets the tool-approval gate and policy, or null when tool calls run without
    /// asking. A null value is the default and preserves the pre-gate behavior exactly.</summary>
    public AgentToolApprovalOptions? ToolApproval { get; init; }

    internal AgentInteractionTools? InteractionTools { get; init; }

    /// <summary>The clock the turn-duration budget schedules against; tests substitute a fake
    /// clock to advance a paused or active budget deterministically.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // Hosts select their output consumer; child ownership derives its own target at admission.
    internal AgentOutputTarget? OutputTarget { get; init; }

    internal void Validate()
    {
        if (RuntimeStateSources.IsDefault)
            throw new ArgumentException("Runtime state sources must be initialized.", nameof(RuntimeStateSources));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in RuntimeStateSources)
            if (source.Name.Length is 0 or > 64 || !names.Add(source.Name) ||
                source.Name.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new ArgumentException("Runtime state sources require unique identifiers.", nameof(RuntimeStateSources));
        if (SystemInstructions.IsDefault)
            throw new ArgumentException("System instruction messages must be an initialized immutable array.", nameof(SystemInstructions));
        foreach (var instruction in SystemInstructions) ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInstructionCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetainedTurns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHistoryBytes, 1);
        if (AutoCompactionThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(AutoCompactionThreshold), AutoCompactionThreshold,
                "The automatic compaction threshold must be between zero and one.");
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionRetainTurns, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionMaxSummaryCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionInputCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInputCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxResponseCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxModelIterationsPerTurn, 1);
        if (MaxTurnStopContinuations is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(MaxTurnStopContinuations), MaxTurnStopContinuations,
                "TurnStop continuations must be between 0 and 5.");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTurnDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolCallsPerTurn, 1);
        if (MaxBuiltinToolCalls is { } limit)
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, nameof(MaxBuiltinToolCalls));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolArgumentsBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolResultBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolProgressEventsPerCall, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(EventBufferCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolPresentationBytes, 1);
        Subagents?.Validate();
        ToolApproval?.Validate();
    }
}

/// <summary>Binds the approval gate to its policy for one run.</summary>
public sealed record AgentToolApprovalOptions
{
    /// <summary>Gets the gate that performs the decision.</summary>
    public required IAgentToolApprovalGate Gate { get; init; }

    /// <summary>Gets the policy deciding which tools need a decision.</summary>
    public AgentToolApprovalPolicy Policy { get; init; } = new();

    /// <summary>Gets the session-scoped memory of "always allow" decisions.</summary>
    public AgentToolApprovalMemory? Memory { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Gate);
        ArgumentNullException.ThrowIfNull(Policy);
        ArgumentNullException.ThrowIfNull(Policy.Require);
    }
}

/// <summary>Well-known <see cref="Microsoft.Extensions.AI.ChatOptions.AdditionalProperties" />
/// keys the runtime sets per model request. Provider adapters read these to honor per-request
/// ceilings that have no dedicated Microsoft.Extensions.AI surface.</summary>
internal static class AgentChatOptionKeys
{
    /// <summary>The per-request ceiling on provider-side built-in tool calls
    /// (<see cref="AgentSessionOptions.MaxBuiltinToolCalls" />).</summary>
    internal const string MaxBuiltinToolCalls = "maieutics.maxBuiltinToolCalls";

    /// <summary>Set by a provider's degradation guard on its one safe retry, so the adapter
    /// omits the rejected reasoning parameters.</summary>
    internal const string DisableReasoning = "maieutics.disableReasoning";

    /// <summary>Set by a provider's degradation guard on its one safe retry, so the Responses
    /// adapter stops declaring the native apply_patch tool and tool visibility falls back to the
    /// standard edit functions.</summary>
    internal const string DisableApplyPatch = "maieutics.disableApplyPatch";

    /// <summary>Set by a provider's degradation guard on its one safe retry, so the adapter omits
    /// prompt-cache breakpoints.</summary>
    internal const string DisablePromptCaching = "maieutics.disablePromptCaching";
}

internal sealed record AgentInteractionTools(
    AIFunction RequestInput, AIFunction ListRequests, AIFunction AnswerRequest, bool HumanRequests)
{
    internal bool Contains(AIFunction function) =>
        ReferenceEquals(function, RequestInput) || ReferenceEquals(function, ListRequests) ||
        ReferenceEquals(function, AnswerRequest);
}

internal sealed record AgentParentRun(
    AgentSessionId SessionId, AgentRunId RunId, int MaxToolResultBytes, Func<bool>? IsClosing = null,
    bool HumanApprovalAllowed = true);

/// <summary>Identifies the outermost session and run of a spawn chain whose frontend stream
/// displays the spawned child. A nested child rolls its display frames up to this ancestor so
/// one spawn tree rides one stream; a detached (session-scoped) child has no owning run.</summary>
internal sealed record AgentSubagentOwner(
    AgentSessionId SessionId,
    AgentRunId? RunId,
    Action<AgentSubagentResult>? RecordResult = null);
