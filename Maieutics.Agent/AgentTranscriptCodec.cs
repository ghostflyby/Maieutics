using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

internal static class AgentTranscriptCodec
{
    internal const string ContinuationFeedbackPropertyName = "maieutics.continuationFeedback";
    internal const string ContinuationAttemptPropertyName = "maieutics.continuationAttempt";
    internal const string ContinuationMaxPropertyName = "maieutics.continuationMax";
    internal const string ContinuationReasonPropertyName = "maieutics.continuationReason";
    internal const string ToolTransformNotePropertyName = "maieutics.toolTransformNote";

    private static readonly JsonSerializerOptions SerializerOptions =
        new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    private static readonly JsonTypeInfo<ChatMessage[]> ChatMessageArrayTypeInfo =
        (JsonTypeInfo<ChatMessage[]>)SerializerOptions.GetTypeInfo(typeof(ChatMessage[]));

    internal static AgentTranscriptState CreateInitialState(AgentSessionId sessionId)
    {
        return new AgentTranscriptState(sessionId, 0, []);
    }

    internal static AgentTranscriptStateTurn DetachPrivateTurn(
        AgentRunId runId,
        AgentModelIdentity? modelIdentity,
        IReadOnlyList<ChatMessage> messages,
        bool truncated = false,
        AgentAuthoredInput? authoredInput = null,
        bool summary = false,
        AgentTurnUsage? usage = null,
        int summaryRetainedTurns = 0,
        AgentSummaryCoverage? summaryCoverage = null,
        ImmutableArray<AgentToolPresentation> toolPresentations = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ValidateMessages(messages);
        var serialized = SerializeMessages(messages);
        var canonical = DeserializeMessages(serialized);
        // Turns are immutable once committed, so their sanitized public projection is computed
        // and serialized exactly once here; snapshots and run results later deserialize the
        // cached bytes into fresh instances instead of re-sanitizing every content item.
        var publicBytes = SerializeMessages(CreatePublicMessages(canonical, detached: true));
        return new AgentTranscriptStateTurn(
            runId,
            modelIdentity,
            serialized,
            publicBytes,
            truncated,
            authoredInput,
            summary,
            usage,
            summaryRetainedTurns,
            summaryCoverage)
        {
            ToolPresentations = toolPresentations.IsDefault ? [] : toolPresentations
        };
    }

    internal static ChatMessage DetachPrivateMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return DetachPrivateMessages([message])[0];
    }

    internal static IReadOnlyList<ChatMessage> DetachPrivateMessages(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ValidateMessages(messages);
        return DeserializeMessages(SerializeMessages(messages));
    }

    internal static ChatMessage CreatePublicMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ProjectPublicMessage(message, null);
    }

    private static ChatMessage ProjectPublicMessage(ChatMessage message, ChatMessage? detached)
    {
        var contents = message.Contents;
        if (detached is null && contents.Count > 0)
        {
            // One JSON pass per message instead of one per content: detached contents mirror the
            // source list one-to-one, so the skip and sanitize decisions below are identical to
            // per-content detachment. A compatibility failure falls back to the per-content path,
            // which drops only the content that cannot be detached.
            try
            {
                detached = DetachPrivateMessages([message])[0];
            }
            catch (AgentContentCompatibilityException)
            {
            }
        }

        var publicContents = new List<AIContent>(contents.Count);
        if (detached is not null && detached.Contents.Count == contents.Count)
        {
            for (var index = 0; index < contents.Count; index++)
            {
                ValidateContent(contents[index]);
                if (contents[index] is TextReasoningContent) continue;

                var publicContent = detached.Contents[index];
                SanitizePublicContent(publicContent);
                publicContents.Add(publicContent);
            }
        }
        else
        {
            foreach (var content in contents)
            {
                ValidateContent(content);
                if (content is TextReasoningContent) continue;

                try
                {
                    publicContents.Add(CreatePublicContent(content));
                }
                catch (AgentContentCompatibilityException)
                {
                    // Compatibility is enforced atomically when the complete private turn is committed.
                }
            }
        }

        var publicMessage = new ChatMessage(message.Role, publicContents)
        {
            AuthorName = message.AuthorName,
            CreatedAt = message.CreatedAt,
            MessageId = message.MessageId
        };
        if (AgentRuntimeNotifications.SourceOf(message) is { } source)
        {
            publicMessage.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentRuntimeNotifications.SourceProperty] = source
            };
        }
        else if (IsContinuationFeedback(message))
        {
            var properties = new AdditionalPropertiesDictionary
            {
                [ContinuationFeedbackPropertyName] = true
            };
            if (TryReadInt(message, ContinuationAttemptPropertyName) is { } attempt)
                properties[ContinuationAttemptPropertyName] = attempt;
            if (TryReadInt(message, ContinuationMaxPropertyName) is { } maximum)
                properties[ContinuationMaxPropertyName] = maximum;
            if (TryReadString(message, ContinuationReasonPropertyName) is { } reason)
                properties[ContinuationReasonPropertyName] = reason;
            publicMessage.AdditionalProperties = properties;
        }
        else if (ReadToolTransformNote(message) is { } note)
        {
            publicMessage.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ToolTransformNotePropertyName] = note
            };
        }
        return publicMessage;
    }

    internal static bool IsContinuationFeedback(ChatMessage message) =>
        message.AdditionalProperties is { } properties &&
        properties.TryGetValue(ContinuationFeedbackPropertyName, out var marker) &&
        marker is true or JsonElement { ValueKind: JsonValueKind.True };

    internal static int? ReadContinuationAttempt(ChatMessage message) =>
        TryReadInt(message, ContinuationAttemptPropertyName);

    internal static int? ReadContinuationMax(ChatMessage message) =>
        TryReadInt(message, ContinuationMaxPropertyName);

    internal static string? ReadContinuationReason(ChatMessage message) =>
        TryReadString(message, ContinuationReasonPropertyName);

    internal static string? ReadToolTransformNote(ChatMessage message) =>
        TryReadString(message, ToolTransformNotePropertyName);

    private static int? TryReadInt(ChatMessage message, string name)
    {
        if (message.AdditionalProperties is not { } properties ||
            !properties.TryGetValue(name, out var value)) return null;
        return value switch
        {
            int number => number,
            long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var parsed) =>
                parsed,
            _ => null
        };
    }

    internal static string? TryReadString(ChatMessage message, string name)
    {
        if (message.AdditionalProperties is not { } properties ||
            !properties.TryGetValue(name, out var value)) return null;
        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
    }

    /// <summary>Projects every message onto its sanitized public form; callers that need fresh
    /// instances deserialize <see cref="AgentTranscriptStateTurn.PublicBytes" /> instead.</summary>
    internal static ChatMessage[] CreatePublicMessages(IReadOnlyList<ChatMessage> messages, bool detached = false)
    {
        var publicMessages = new ChatMessage[messages.Count];
        for (var index = 0; index < messages.Count; index++)
            publicMessages[index] = ProjectPublicMessage(messages[index], detached ? messages[index] : null);

        return publicMessages;
    }

    internal static AIContent CreatePublicContent(AIContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        ValidateContent(content);
        var detached = DetachPrivateMessages([new ChatMessage(ChatRole.Tool, [content])])[0].Contents.Single();
        SanitizePublicContent(detached);
        return detached;
    }

    internal static AgentTranscript CreatePublicTranscript(AgentTranscriptState state)
    {
        // Each committed turn caches its sanitized public serialization, so a snapshot or run
        // result deserializes cached bytes into fresh instances (consumers may mutate what they
        // receive) without re-sanitizing every content item of the retained history.
        var turns = ImmutableArray.CreateBuilder<AgentTranscriptTurn>(state.Turns.Length);
        foreach (var turn in state.Turns)
            turns.Add(new AgentTranscriptTurn(
                turn.RunId,
                DeserializeMessages(turn.PublicBytes),
                turn.ModelIdentity,
                turn.Truncated,
                turn.IsSummary,
                turn.Usage)
            {
                AuthoredInput = turn.AuthoredInput,
                SummaryRetainedTurns = turn.SummaryRetainedTurns,
                SummaryCoverage = turn.SummaryCoverage,
                ToolPresentations = turn.ToolPresentations
            });

        return new AgentTranscript(state.SessionId, state.Version, turns.ToImmutable());
    }

    internal static byte[] SerializeMessages(IReadOnlyList<ChatMessage> messages)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(messages as ChatMessage[] ?? messages.ToArray(), ChatMessageArrayTypeInfo);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw CreateCompatibilityException(messages, exception);
        }
    }

    internal static ChatMessage[] DeserializeMessages(ReadOnlySpan<byte> messages)
    {
        return JsonSerializer.Deserialize(messages, ChatMessageArrayTypeInfo)
               ?? throw new JsonException("A canonical Agent transcript turn contains no message array.");
    }

    private static AgentContentCompatibilityException CreateCompatibilityException(
        IReadOnlyList<ChatMessage> messages,
        Exception innerException)
    {
        foreach (var message in messages)
            foreach (var content in message.Contents)
                try
                {
                    _ = JsonSerializer.SerializeToUtf8Bytes(
                        [new ChatMessage(message.Role, [content])],
                        ChatMessageArrayTypeInfo);
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException)
                {
                    return new AgentContentCompatibilityException(
                        content.GetType().FullName ?? content.GetType().Name,
                        innerException);
                }

        return new AgentContentCompatibilityException(
            typeof(ChatMessage).FullName ?? nameof(ChatMessage),
            innerException);
    }

    private static void ValidateMessages(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            ValidateValue(message.AdditionalProperties, visited);
            foreach (var content in message.Contents) ValidateContent(content, visited);
        }
    }

    private static void ValidateContent(AIContent content)
    {
        ValidateContent(content, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    private static void ValidateContent(AIContent content, HashSet<object> visited)
    {
        if (!visited.Add(content)) return;

        ValidateValue(content.AdditionalProperties, visited);
        if (content.Annotations is not null)
            foreach (var annotation in content.Annotations)
                ValidateValue(annotation.AdditionalProperties, visited);

        switch (content)
        {
            case DataContent data:
                ValidateDataContent(data);
                break;
            case CodeInterpreterToolCallContent call:
                ValidateContents(call.Inputs, visited);
                break;
            case CodeInterpreterToolResultContent result:
                ValidateContents(result.Outputs, visited);
                break;
            case ImageGenerationToolResultContent result:
                ValidateContents(result.Outputs, visited);
                break;
            case McpServerToolResultContent result:
                ValidateContents(result.Outputs, visited);
                break;
            case WebSearchToolResultContent result:
                ValidateContents(result.Outputs, visited);
                break;
            case WebSearchToolCallContent call:
                if (call.Queries is not null)
                    foreach (var query in call.Queries)
                        if (query is null)
                            throw new AgentContentCompatibilityException(
                                nameof(WebSearchToolCallContent),
                                new JsonException("A web search tool call contains a null query."));

                break;
            case ToolApprovalRequestContent request:
                ValidateContent(request.ToolCall, visited);
                break;
            case ToolApprovalResponseContent response:
                ValidateContent(response.ToolCall, visited);
                break;
            case FunctionCallContent call:
                ValidateValue(call.Arguments, visited);
                break;
            case FunctionResultContent result:
                ValidateValue(result.Result, visited);
                break;
            case McpServerToolCallContent call:
                ValidateValue(call.Arguments, visited);
                break;
            case ErrorContent error:
                ValidateValue(error.Details, visited);
                break;
        }
    }

    private static void ValidateContents(IEnumerable<AIContent>? contents, HashSet<object> visited)
    {
        if (contents is null) return;

        foreach (var content in contents) ValidateContent(content, visited);
    }

    private static void ValidateValue(object? value, HashSet<object> visited)
    {
        switch (value)
        {
            case null or string or JsonElement or JsonNode:
                return;
            case AIContent content:
                ValidateContent(content, visited);
                return;
            case IEnumerable<AIContent> contents:
                ValidateContents(contents, visited);
                return;
            case byte[] or Memory<byte> or ReadOnlyMemory<byte> or ArraySegment<byte>:
                throw CreateInlineBinaryException(value.GetType().Name);
        }

        if (string.Equals(value.GetType().FullName, "System.BinaryData", StringComparison.Ordinal))
            throw CreateInlineBinaryException(value.GetType().Name);

        if (value.GetType().IsValueType || !visited.Add(value)) return;

        switch (value)
        {
            case IEnumerable<KeyValuePair<string, object?>> properties:
                foreach (var (_, item) in properties) ValidateValue(item, visited);

                break;
            case IDictionary dictionary:
                foreach (DictionaryEntry entry in dictionary) ValidateValue(entry.Value, visited);

                break;
            case IEnumerable sequence:
                foreach (var item in sequence) ValidateValue(item, visited);

                break;
        }
    }

    /// <summary>Collects the distinct object addresses referenced by one turn: blob reference
    /// content and truncated tool envelopes that name a stored object. The transcript store uses
    /// this to track reachability for garbage collection.</summary>
    internal static IReadOnlyList<string> CollectObjectReferences(IReadOnlyList<ChatMessage> messages)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var image in AgentMedia.References(message)) references.Add(image.Sha256);
            foreach (var content in message.Contents)
            {
                if (AgentBlobContent.TryParse(content, out var descriptor))
                    references.Add(descriptor.Sha256);

                if (content is FunctionResultContent { Result: JsonElement { ValueKind: JsonValueKind.Object } envelope } &&
                    envelope.TryGetProperty("object", out var objectProperty) &&
                    objectProperty.ValueKind == JsonValueKind.Object &&
                    objectProperty.TryGetProperty("sha256", out var shaProperty) &&
                    shaProperty.ValueKind == JsonValueKind.String)
                {
                    var sha256 = shaProperty.GetString();
                    if (sha256 is { Length: 64 } && sha256.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
                        references.Add(sha256);
                }
            }
        }

        return references.ToArray();
    }

    private static void ValidateDataContent(DataContent data)
    {
        // A blob reference is small structured JSON naming large stored bytes; it never inlines
        // binary and is validated so a broken descriptor cannot enter the canonical transcript.
        if (string.Equals(data.MediaType, AgentBlobContent.MediaType, StringComparison.OrdinalIgnoreCase))
        {
            AgentBlobContent.Validate(data);
            return;
        }

        if (!string.Equals(data.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw CreateInlineBinaryException(data.MediaType);

        try
        {
            using var _ = JsonDocument.Parse(data.Data);
        }
        catch (JsonException)
        {
            throw new AgentUnsupportedResponseException(
                "The model provider returned application/json DataContent that is not valid UTF-8 JSON.");
        }
    }

    private static AgentUnsupportedResponseException CreateInlineBinaryException(string? description)
    {
        return new AgentUnsupportedResponseException(
            $"The model provider returned unsupported inline binary content '{description ?? "unknown"}'. " +
            "Binary content requires an artifact reference.");
    }

    private static void SanitizePublicContent(AIContent content)
    {
        content.RawRepresentation = null;
        content.AdditionalProperties = null;
        if (content.Annotations is null) return;

        foreach (var annotation in content.Annotations)
        {
            annotation.RawRepresentation = null;
            annotation.AdditionalProperties = null;
        }
    }
}

internal sealed record AgentTranscriptState(
    AgentSessionId SessionId,
    long Version,
    ImmutableArray<AgentTranscriptStateTurn> Turns)
{
    internal long RetainedBytes { get; } = Turns.Sum(static turn => turn.RetainedByteCount);
}

internal sealed record AgentTranscriptStateTurn(
    AgentRunId RunId,
    AgentModelIdentity? ModelIdentity,
    byte[] CanonicalBytes,
    byte[] PublicBytes,
    bool Truncated,
    AgentAuthoredInput? AuthoredInput = null,
    bool IsSummary = false,
    AgentTurnUsage? Usage = null,
    int SummaryRetainedTurns = 0,
    AgentSummaryCoverage? SummaryCoverage = null)
{
    internal ImmutableArray<AgentToolPresentation> ToolPresentations { get; init; } = [];

    /// <summary>Gets the compact UTF-8 JSON byte size of the canonical messages; the history
    /// byte budget counts this per turn.</summary>
    internal int MessageByteCount => CanonicalBytes.Length;
    internal long RetainedByteCount => CanonicalBytes.LongLength + (AuthoredInput?.ByteEstimate ?? 0);
}
