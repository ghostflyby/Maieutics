using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Identifies an Agent session.</summary>
public readonly record struct AgentSessionId
{
    /// <summary>Initializes a session identifier.</summary>
    public AgentSessionId(Guid value)
    {
        if (value == Guid.Empty)
            throw new ArgumentException("Agent session identifiers cannot be empty.", nameof(value));

        Value = value;
    }

    /// <summary>Gets the underlying value.</summary>
    public Guid Value { get; }

    /// <summary>Creates a new identifier as a UUIDv7: the 48-bit millisecond timestamp sorts
    /// chronologically, so directory listings order approximately by creation time and SQLite
    /// B-tree inserts stay time-local. Ordering within one millisecond is not guaranteed.</summary>
    public static AgentSessionId Create()
    {
        return new AgentSessionId(Guid.CreateVersion7());
    }

    /// <summary>Parses the canonical 32-character lowercase hexadecimal form produced by
    /// <see cref="ToString" />. Returns false for any other shape or the empty guid.</summary>
    public static bool TryParse(string? text, out AgentSessionId sessionId)
    {
        if (!string.IsNullOrEmpty(text) &&
            Guid.TryParseExact(text, "N", out var value) &&
            value != Guid.Empty)
        {
            sessionId = new AgentSessionId(value);
            return true;
        }

        sessionId = default;
        return false;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Value.ToString("N");
    }
}

/// <summary>Identifies one Agent run.</summary>
public readonly record struct AgentRunId
{
    /// <summary>Initializes a run identifier.</summary>
    public AgentRunId(Guid value)
    {
        if (value == Guid.Empty) throw new ArgumentException("Agent run identifiers cannot be empty.", nameof(value));

        Value = value;
    }

    /// <summary>Gets the underlying value.</summary>
    public Guid Value { get; }

    /// <summary>Creates a new identifier.</summary>
    public static AgentRunId Create()
    {
        return new AgentRunId(Guid.NewGuid());
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Value.ToString("N");
    }
}

/// <summary>Identifies one transcript message.</summary>
public readonly record struct AgentMessageId
{
    /// <summary>Initializes a message identifier.</summary>
    public AgentMessageId(Guid value)
    {
        if (value == Guid.Empty)
            throw new ArgumentException("Agent message identifiers cannot be empty.", nameof(value));

        Value = value;
    }

    /// <summary>Gets the underlying value.</summary>
    public Guid Value { get; }

    /// <summary>Creates a new identifier.</summary>
    public static AgentMessageId Create()
    {
        return new AgentMessageId(Guid.NewGuid());
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Value.ToString("N");
    }
}

/// <summary>Identifies a configured model profile independently of any provider SDK.</summary>
public readonly record struct AgentModelProfileId
{
    /// <summary>Initializes a model profile identifier.</summary>
    public AgentModelProfileId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 64 || !IsAsciiLetterOrDigit(value[0]) ||
            value.AsSpan(1).ContainsAnyExcept(
                "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-"))
            throw new ArgumentException(
                "Agent model profile identifiers must match [A-Za-z0-9][A-Za-z0-9_-]{0,63}.",
                nameof(value));

        Value = value;
    }

    /// <summary>Gets the configured profile identifier.</summary>
    public string Value { get; }

    /// <inheritdoc />
    public override string ToString()
    {
        return Value ?? string.Empty;
    }

    private static bool IsAsciiLetterOrDigit(char value)
    {
        return value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
    }
}

/// <summary>Identifies the configured provider and model used by an Agent run.</summary>
public sealed record AgentModelIdentity
{
    /// <summary>Initializes a provider-neutral model identity.</summary>
    public AgentModelIdentity(AgentModelProfileId profileId, string provider, string model)
    {
        if (string.IsNullOrEmpty(profileId.Value))
            throw new ArgumentException("Agent model profile identifiers cannot be empty.", nameof(profileId));

        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ProfileId = profileId;
        Provider = provider;
        Model = model;
    }

    /// <summary>Gets the configured profile identifier.</summary>
    public AgentModelProfileId ProfileId { get; }

    /// <summary>Gets the provider family name.</summary>
    public string Provider { get; }

    /// <summary>Gets the provider-specific model identifier.</summary>
    public string Model { get; }
}

/// <summary>Describes model behaviors that an Agent run may require.</summary>
[Flags]
public enum AgentModelCapabilities
{
    /// <summary>No model behavior is declared.</summary>
    None = 0,

    /// <summary>The model supports streamed textual responses.</summary>
    StreamingText = 1,

    /// <summary>The model supports function-based tool calls.</summary>
    FunctionCalling = 2,

    /// <summary>The selected model and adapter support native image inputs.</summary>
    ImageInput = 4,

    /// <summary>The selected model and adapter support native document inputs such as PDF.</summary>
    DocumentInput = 8
}

/// <summary>Represents the input submitted for one Agent run.</summary>
public sealed record AgentTurn
{
    /// <summary>Initializes a turn from typed content.</summary>
    public AgentTurn(ImmutableArray<AIContent> contents)
    {
        if (contents.IsDefault)
            throw new ArgumentException("Agent turn contents must be initialized.", nameof(contents));

        Contents = contents;
    }

    /// <summary>Gets the ordered input content.</summary>
    public ImmutableArray<AIContent> Contents { get; }

    internal AgentAuthoredInput? AuthoredInput { get; init; }

    /// <summary>Creates a text-only turn.</summary>
    public static AgentTurn FromText(string text)
    {
        return new AgentTurn([new TextContent(text)]);
    }
}

/// <summary>Represents an immutable snapshot of committed conversation history.</summary>
public sealed record AgentTranscript
{
    /// <summary>Initializes a transcript snapshot.</summary>
    public AgentTranscript(
        AgentSessionId sessionId,
        long version,
        ImmutableArray<AgentTranscriptTurn> turns)
    {
        if (sessionId.Value == Guid.Empty)
            throw new ArgumentException("Agent session identifiers cannot be empty.", nameof(sessionId));

        ArgumentOutOfRangeException.ThrowIfNegative(version);
        if (turns.IsDefault)
            throw new ArgumentException("Transcript turns must be initialized and non-null.", nameof(turns));

        SessionId = sessionId;
        Version = version;
        Turns = turns;
    }

    /// <summary>Gets the session identifier.</summary>
    public AgentSessionId SessionId { get; }

    /// <summary>Gets the committed transcript version.</summary>
    public long Version { get; }

    /// <summary>Gets the committed turns, including interrupted turns marked as truncated.</summary>
    public ImmutableArray<AgentTranscriptTurn> Turns { get; }
}

/// <summary>Token usage a provider reported for one committed turn, summed across the turn's
/// model iterations. Absent counts are unknown rather than zero, and cached or reasoning tokens
/// are subsets of the input and output counts they refine — never additional totals.</summary>
public sealed record AgentTurnUsage
{
    /// <summary>The additional usage count some providers report for prompt-cache writes.</summary>
    internal const string CacheCreationInputTokensName = "cache_creation_input_tokens";

    /// <summary>Initializes one turn's usage counters.</summary>
    public AgentTurnUsage(
        long? inputTokens = null,
        long? outputTokens = null,
        long? totalTokens = null,
        long? cachedInputTokens = null,
        long? cacheCreationInputTokens = null,
        long? reasoningTokens = null)
    {
        if (inputTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(inputTokens), inputTokens, "Usage counts cannot be negative.");
        if (outputTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(outputTokens), outputTokens, "Usage counts cannot be negative.");
        if (totalTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(totalTokens), totalTokens, "Usage counts cannot be negative.");
        if (cachedInputTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(cachedInputTokens), cachedInputTokens,
                "Usage counts cannot be negative.");
        if (cacheCreationInputTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(cacheCreationInputTokens), cacheCreationInputTokens,
                "Usage counts cannot be negative.");
        if (reasoningTokens is < 0)
            throw new ArgumentOutOfRangeException(nameof(reasoningTokens), reasoningTokens,
                "Usage counts cannot be negative.");
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
        TotalTokens = totalTokens;
        CachedInputTokens = cachedInputTokens;
        CacheCreationInputTokens = cacheCreationInputTokens;
        ReasoningTokens = reasoningTokens;
    }

    /// <summary>Gets the input tokens, including cached and cache-creation tokens.</summary>
    public long? InputTokens { get; }

    /// <summary>Gets the output tokens, including reasoning tokens.</summary>
    public long? OutputTokens { get; }

    /// <summary>Gets the provider-reported total, when the provider reports one.</summary>
    public long? TotalTokens { get; }

    /// <summary>Gets the input tokens served from a provider prompt cache.</summary>
    public long? CachedInputTokens { get; }

    /// <summary>Gets the input tokens the provider wrote to its prompt cache.</summary>
    public long? CacheCreationInputTokens { get; }

    /// <summary>Gets the reasoning tokens the model spent inside its output.</summary>
    public long? ReasoningTokens { get; }

    /// <summary>Gets whether the provider reported no counter at all.</summary>
    internal bool IsEmpty => InputTokens is null && OutputTokens is null && TotalTokens is null &&
                             CachedInputTokens is null && CacheCreationInputTokens is null &&
                             ReasoningTokens is null;

    /// <summary>Projects provider usage details, including provider-specific additional counts.</summary>
    internal static AgentTurnUsage? FromDetails(UsageDetails? details)
    {
        if (details is null) return null;
        long? cacheCreation = null;
        if (details.AdditionalCounts is { } counts &&
            counts.TryGetValue(CacheCreationInputTokensName, out var reported))
            cacheCreation = reported;
        var usage = new AgentTurnUsage(
            details.InputTokenCount,
            details.OutputTokenCount,
            details.TotalTokenCount,
            details.CachedInputTokenCount,
            cacheCreation,
            details.ReasoningTokenCount);
        return usage.IsEmpty ? null : usage;
    }
}

/// <summary>Represents one atomically committed Agent turn.</summary>
public sealed record AgentTranscriptTurn
{
    /// <summary>Initializes a transcript turn with its model identity.</summary>
    /// <param name="runId">The run that produced the turn.</param>
    /// <param name="messages">The canonical messages of the turn.</param>
    /// <param name="modelIdentity">The model that produced the turn, when known.</param>
    /// <param name="truncated">Whether the turn was interrupted or exhausted its budget.</param>
    /// <param name="summary">Whether this turn is a durable history summary that replaced older
    /// turns. The raw replaced turns stay in the transcript store for audit and export.</param>
    /// <param name="usage">The provider-reported usage the turn accumulated, when any.</param>
    public AgentTranscriptTurn(
        AgentRunId runId,
        IReadOnlyList<ChatMessage> messages,
        AgentModelIdentity? modelIdentity = null,
        bool truncated = false,
        bool summary = false,
        AgentTurnUsage? usage = null)
    {
        if (runId.Value == Guid.Empty)
            throw new ArgumentException("Agent run identifiers cannot be empty.", nameof(runId));

        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
            throw new ArgumentException("Transcript turn messages must be initialized and non-empty.",
                nameof(messages));

        if (messages[0].Role != ChatRole.User || (!truncated && messages[^1].Role != ChatRole.Assistant))
            throw new ArgumentException(
                "A transcript turn must begin with a user message; an untruncated turn must end with an assistant message.",
                nameof(messages));

        RunId = runId;
        Messages = messages;
        ModelIdentity = modelIdentity;
        Truncated = truncated;
        IsSummary = summary;
        Usage = usage;
    }

    /// <summary>Gets the run that produced this turn.</summary>
    public AgentRunId RunId { get; }

    /// <summary>Gets all messages in provider order, including tool calls and results.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; }

    /// <summary>Gets the configured model identity that produced the turn, when known.</summary>
    public AgentModelIdentity? ModelIdentity { get; }

    /// <summary>Gets whether the turn was interrupted or exhausted its budget before a validated final answer.</summary>
    public bool Truncated { get; }

    /// <summary>Gets whether the turn is a durable summary that replaced older turns in the
    /// replayed history. The replaced turns remain in the transcript store.</summary>
    public bool IsSummary { get; }

    /// <summary>Gets the number of ordinary turns preceding this summary in storage that
    /// still follow it in model replay. Zero also represents summaries stored without this metadata.</summary>
    public int SummaryRetainedTurns { get; init; }

    /// <summary>Gets the exact turns replaced and retained by this summary when the store records them.</summary>
    public AgentSummaryCoverage? SummaryCoverage { get; init; }

    /// <summary>Gets the provider-reported token usage of the turn, when the provider reported
    /// any.</summary>
    public AgentTurnUsage? Usage { get; }

    internal ImmutableArray<AgentChildRunReport> ChildReports { get; init; } = [];

    internal AgentAuthoredInput? AuthoredInput { get; init; }

    internal ImmutableArray<AgentToolPresentation> ToolPresentations { get; init; } = [];
}

/// <summary>Represents the successful terminal result of one Agent run.</summary>
public sealed record AgentRunResult
{
    /// <summary>Initializes a successful run result with its model identity.</summary>
    public AgentRunResult(
        AgentRunId runId,
        ChatMessage userMessage,
        ChatMessage assistantMessage,
        AgentTranscript transcript,
        AgentModelIdentity? modelIdentity = null,
        bool truncated = false,
        UsageDetails? usage = null)
    {
        if (runId.Value == Guid.Empty)
            throw new ArgumentException("Agent run identifiers cannot be empty.", nameof(runId));

        RunId = runId;
        UserMessage = userMessage ?? throw new ArgumentNullException(nameof(userMessage));
        AssistantMessage = assistantMessage ?? throw new ArgumentNullException(nameof(assistantMessage));
        Transcript = transcript ?? throw new ArgumentNullException(nameof(transcript));
        ModelIdentity = modelIdentity;
        Truncated = truncated;
        Usage = usage;
    }

    internal IReadOnlyList<AgentObjectDescriptor> Images { get; init; } = [];

    /// <summary>Gets the run identifier.</summary>
    public AgentRunId RunId { get; }

    /// <summary>Gets the committed user message.</summary>
    public ChatMessage UserMessage { get; }

    /// <summary>Gets the committed assistant message.</summary>
    public ChatMessage AssistantMessage { get; }

    /// <summary>Gets the transcript after commit.</summary>
    public AgentTranscript Transcript { get; }

    /// <summary>Gets the configured model identity used throughout the run, when known.</summary>
    public AgentModelIdentity? ModelIdentity { get; }

    /// <summary>Gets whether the turn exhausted its budget and committed partial progress.</summary>
    public bool Truncated { get; }

    /// <summary>Gets the token usage the provider reported across the run's model
    /// iterations, or <see langword="null" /> when the provider reported none.</summary>
    public UsageDetails? Usage { get; }
}

/// <summary>Represents one normalized event emitted by an Agent run.</summary>
public abstract record AgentEvent
{
    /// <summary>Initializes an Agent event.</summary>
    protected AgentEvent(AgentRunId runId, long sequence)
    {
        if (runId.Value == Guid.Empty)
            throw new ArgumentException("Agent run identifiers cannot be empty.", nameof(runId));

        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        RunId = runId;
        Sequence = sequence;
    }

    /// <summary>Gets the owning run identifier.</summary>
    public AgentRunId RunId { get; }

    /// <summary>Gets the strictly increasing run-local sequence number.</summary>
    public long Sequence { get; }
}

/// <summary>Represents an assistant text fragment.</summary>
public sealed record AgentTextDelta : AgentEvent
{
    /// <summary>Initializes a text delta.</summary>
    public AgentTextDelta(
        AgentRunId runId,
        long sequence,
        AgentMessageId messageId,
        string text) : base(runId, sequence)
    {
        if (messageId.Value == Guid.Empty)
            throw new ArgumentException("Agent message identifiers cannot be empty.", nameof(messageId));

        MessageId = messageId;
        Text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <summary>Gets the assistant message identifier.</summary>
    public AgentMessageId MessageId { get; }

    /// <summary>Gets the text fragment.</summary>
    public string Text { get; }
}

/// <summary>Represents a provider-approved, displayable reasoning summary fragment.</summary>
public sealed record AgentReasoningSummaryDelta : AgentEvent
{
    /// <summary>The update additional-property key adapters use for explicitly displayable summaries.
    /// Its value is a string fragment, never private reasoning or opaque replay state.</summary>
    public const string UpdatePropertyName = "maieutics.reasoningSummaryDelta";

    /// <summary>Initializes a summary delta correlated with its assistant message.</summary>
    public AgentReasoningSummaryDelta(
        AgentRunId runId,
        long sequence,
        AgentMessageId messageId,
        string text) : base(runId, sequence)
    {
        if (messageId.Value == Guid.Empty)
            throw new ArgumentException("Agent message identifiers cannot be empty.", nameof(messageId));
        MessageId = messageId;
        Text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <summary>Gets the assistant message identifier.</summary>
    public AgentMessageId MessageId { get; }

    /// <summary>Gets the displayable summary fragment.</summary>
    public string Text { get; }
}

/// <summary>Represents a non-fatal provider capability diagnostic for the user, such as a
/// deterministic rejection that triggered a safe fallback. It never changes the run outcome.</summary>
public sealed record AgentProviderNotice : AgentEvent
{
    /// <summary>The update additional-property key a provider degradation guard uses to carry the
    /// notice text.</summary>
    public const string UpdatePropertyName = "maieutics.providerNotice";

    /// <summary>Initializes a provider notice.</summary>
    public AgentProviderNotice(AgentRunId runId, long sequence, string message) : base(runId, sequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        Message = message;
    }

    /// <summary>Gets the concise diagnostic text.</summary>
    public string Message { get; }
}

/// <summary>Represents a fully assembled assistant message.</summary>
public sealed record AgentMessageCompleted : AgentEvent
{
    /// <summary>Initializes a completed-message event.</summary>
    public AgentMessageCompleted(
        AgentRunId runId,
        long sequence,
        AgentMessageId agentMessageId,
        ChatMessage message) : base(runId, sequence)
    {
        if (agentMessageId.Value == Guid.Empty)
            throw new ArgumentException("Agent message identifiers cannot be empty.", nameof(agentMessageId));

        AgentMessageId = agentMessageId;
        Message = message ?? throw new ArgumentNullException(nameof(message));
    }

    /// <summary>Gets the run-local identifier used to correlate streamed text with this message.</summary>
    public AgentMessageId AgentMessageId { get; }

    /// <summary>Gets the assembled assistant message.</summary>
    public ChatMessage Message { get; }

    internal int? TranscriptIndex { get; init; }
}

/// <summary>Indicates that a turn ended because it exhausted its configured budget.</summary>
public sealed record AgentTurnTruncated : AgentEvent
{
    /// <summary>Initializes a truncation event.</summary>
    public AgentTurnTruncated(AgentRunId runId, long sequence) : base(runId, sequence)
    {
    }
}

/// <summary>Reports that a TurnStop verification hook requested another in-run model pass.</summary>
public sealed record AgentTurnContinuationRequested : AgentEvent
{
    /// <summary>Initializes a continuation notification.</summary>
    public AgentTurnContinuationRequested(
        AgentRunId runId,
        long sequence,
        int continuationAttempt,
        int maxContinuations,
        string feedback,
        string? reason = null) : base(runId, sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(continuationAttempt, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxContinuations, 0);
        ArgumentNullException.ThrowIfNull(feedback);
        ContinuationAttempt = continuationAttempt;
        MaxContinuations = maxContinuations;
        Feedback = feedback;
        Reason = reason;
    }

    /// <summary>Gets the one-based continuation attempt about to run.</summary>
    public int ContinuationAttempt { get; }

    /// <summary>Gets the configured maximum number of continuations.</summary>
    public int MaxContinuations { get; }

    /// <summary>Gets the bounded verification feedback driving the continuation.</summary>
    public string Feedback { get; }

    /// <summary>Gets the optional bounded hook reason describing why the continuation was requested.</summary>
    public string? Reason { get; }
}

/// <summary>Describes one model discovered from a provider API endpoint.</summary>
public sealed record AgentModelDescriptor
{
    /// <summary>Initializes a model descriptor.</summary>
    public AgentModelDescriptor(
        string id,
        string provider,
        string? ownedBy = null,
        DateTime? createdAt = null,
        long? contextWindow = null,
        string? family = null,
        long? maxOutputTokens = null,
        IEnumerable<string>? inputModalities = null,
        IEnumerable<string>? outputModalities = null,
        IEnumerable<string>? generationMethods = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        Id = id;
        Provider = provider;
        OwnedBy = ownedBy;
        CreatedAt = createdAt;
        ContextWindow = contextWindow;
        Family = family;
        MaxOutputTokens = maxOutputTokens;
        InputModalities = NormalizeModalities(inputModalities, nameof(inputModalities));
        OutputModalities = NormalizeModalities(outputModalities, nameof(outputModalities));
        GenerationMethods = NormalizeGenerationMethods(generationMethods);
    }

    private static IReadOnlyList<string> NormalizeModalities(
        IEnumerable<string>? modalities,
        string parameterName)
    {
        if (modalities is null) return [];
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var modality in modalities)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modality, parameterName);
            result.Add(modality.Trim());
        }

        return [.. result];
    }

    private static IReadOnlyList<string> NormalizeGenerationMethods(IEnumerable<string>? methods)
    {
        if (methods is null) return [];
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in methods)
            if (!string.IsNullOrWhiteSpace(method))
                result.Add(method.Trim());

        return [.. result];
    }

    /// <summary>Gets the provider-specific model identifier.</summary>
    public string Id { get; }

    /// <summary>Gets the provider family name.</summary>
    public string Provider { get; }

    /// <summary>Gets the organization that owns the model, when known.</summary>
    public string? OwnedBy { get; }

    // CreatedAt and Family are part of the public model-metadata surface: they mirror what
    // the provider reports even where this repository's consumers do not read them yet.

    /// <summary>Gets the model creation timestamp, when known.</summary>
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    public DateTime? CreatedAt { get; }

    /// <summary>Gets the maximum context window size, when known.</summary>
    public long? ContextWindow { get; }

    /// <summary>Gets the maximum output token count the model accepts, when known.</summary>
    public long? MaxOutputTokens { get; }

    /// <summary>Gets the input modalities the model accepts (for example <c>text</c>,
    /// <c>image</c>, <c>pdf</c>), when the source reports them.</summary>
    public IReadOnlyList<string> InputModalities { get; }

    /// <summary>Gets the output modalities the model produces, when the source reports them.</summary>
    public IReadOnlyList<string> OutputModalities { get; }

    /// <summary>Gets the generation methods the endpoint supports for this model (for example
    /// <c>generateContent</c>), when the source reports them.</summary>
    public IReadOnlyList<string> GenerationMethods { get; }

    /// <summary>Gets the model family or architecture group, when known.</summary>
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    public string? Family { get; }
}
