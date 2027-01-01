using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Frontend;

/// <summary>
///     Renders committed Agent history and tool progress into provider-neutral frontend wire
///     values. Microsoft.Extensions.AI content types are consumed here (the Agent boundary's
///     neutral currency) but never serialized as such — the wire shapes are frontend-owned.
/// </summary>
internal static class FrontendTranscriptMapper
{
    // The agent transcript's own serializer options carry a source-generated resolver, so
    // obtaining the object type info statically keeps arbitrary argument values on the
    // NativeAOT path.
    private static readonly JsonTypeInfo<object?> ObjectTypeInfo =
        (JsonTypeInfo<object?>)AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(object));

    internal static string MessageText(FrontendMessage message) =>
        string.Join("\n", message.Parts.Where(part => part.Kind == "text").Select(part => part.Text));

    internal static FrontendMessage ToMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var parts = new List<FrontendMessagePart>(message.Contents.Count);
        var toolNote = AgentTranscriptCodec.ReadToolTransformNote(message);
        foreach (var content in message.Contents)
        {
            var part = ToPart(content);
            if (part is null) continue;
            if (toolNote is not null && part.Kind == "tool_result") part = part with { Note = toolNote };
            parts.Add(part);
        }

        if (AgentRuntimeNotifications.SourceOf(message) is not null)
            return new FrontendMessage("runtime", parts);
        if (AgentTranscriptCodec.IsContinuationFeedback(message))
            return new FrontendMessage(
                "continuation",
                parts,
                AgentTranscriptCodec.ReadContinuationAttempt(message),
                AgentTranscriptCodec.ReadContinuationMax(message),
                AgentTranscriptCodec.ReadContinuationReason(message));
        return new FrontendMessage(ToRole(message.Role), parts);
    }

    internal static FrontendProgressContent ToProgressContent(AIContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content switch
        {
            TextContent text => new FrontendProgressContent("text", Text: text.Text),
            DataContent data => new FrontendProgressContent("json", Value: ParseJsonData(data.Data.Span)),
            _ => new FrontendProgressContent("unknown")
        };
    }

    internal static FrontendTranscript ToTranscript(AgentTranscript transcript)
    {
        return new FrontendTranscript(
            transcript.SessionId.Value.ToString("N"),
            transcript.Version,
            transcript.Turns.Select(turn => ToTurn(turn)).ToArray());
    }

    internal static FrontendTranscriptTurn ToTurn(AgentTranscriptTurn turn, bool sanitize = false) => new(
        turn.RunId.ToString(),
        turn.Truncated,
        turn.ModelIdentity is { } identity
            ? new FrontendModelIdentity(identity.ProfileId.Value, identity.Provider, identity.Model)
            : null,
        (sanitize ? AgentTranscriptCodec.CreatePublicMessages(turn.Messages) : turn.Messages).Select(ToMessage).ToArray(),
        turn.AuthoredInput is { } input ? ToInput(input) : null,
        turn.IsSummary,
        ToUsage(turn.Usage, turn.ModelIdentity),
        turn.SummaryCoverage is { } coverage
            ? new FrontendSummaryCoverage(
                coverage.ReplacedRunIds.Select(static id => id.ToString("N")).ToArray(),
                coverage.RetainedRunIds.Select(static id => id.ToString("N")).ToArray())
            : null)
    {
        ToolPresentations = turn.ToolPresentations
            .Select(static item => new FrontendToolPresentationEntry(item.TranscriptCallId, item.Presentation.Clone()))
            .ToArray()
    };

    /// <summary>Projects a committed turn's usage onto the wire shape.</summary>
    internal static FrontendUsage? ToUsage(AgentTurnUsage? usage, AgentModelIdentity? model) => usage is null
        ? null
        : new FrontendUsage(
            usage.InputTokens ?? 0,
            usage.OutputTokens ?? 0,
            usage.TotalTokens,
            usage.CachedInputTokens,
            usage.CacheCreationInputTokens,
            usage.ReasoningTokens,
            usage.IsEmpty ? null : ModelPricing.Estimate(model?.Model, usage, model?.Provider),
            model is null ? null : ToModel(model));

    /// <summary>Projects live provider usage onto the wire shape.</summary>
    internal static FrontendUsage? ToUsage(UsageDetails? usage, AgentModelIdentity? model)
    {
        if (usage is null) return null;
        var creation = CacheCreationTokens(usage);
        var turnUsage = new AgentTurnUsage(
            usage.InputTokenCount,
            usage.OutputTokenCount,
            usage.TotalTokenCount,
            usage.CachedInputTokenCount,
            creation,
            usage.ReasoningTokenCount);
        return new FrontendUsage(
            usage.InputTokenCount ?? 0,
            usage.OutputTokenCount ?? 0,
            usage.TotalTokenCount,
            usage.CachedInputTokenCount,
            creation,
            usage.ReasoningTokenCount,
            ModelPricing.Estimate(model?.Model, turnUsage, model?.Provider),
            model is null ? null : ToModel(model));
    }

    private static long? CacheCreationTokens(UsageDetails usage) =>
        usage.AdditionalCounts is { } counts &&
        counts.TryGetValue(AgentTurnUsage.CacheCreationInputTokensName, out var creation)
            ? creation
            : null;

    /// <summary>Sums one session's visible turn usage and its per-turn cost estimates.</summary>
    internal static FrontendUsage? ToSessionUsage(IReadOnlyList<Persistence.StoredTurnUsage> turns)
    {
        if (turns.Count == 0) return null;
        long? input = null, output = null, total = null, cached = null, creation = null, reasoning = null;
        double? cost = null;
        var models = new List<FrontendModelIdentity>();
        foreach (var (model, usage) in turns)
        {
            input = Sum(input, usage.InputTokens);
            output = Sum(output, usage.OutputTokens);
            total = Sum(total, usage.TotalTokens);
            cached = Sum(cached, usage.CachedInputTokens);
            creation = Sum(creation, usage.CacheCreationInputTokens);
            reasoning = Sum(reasoning, usage.ReasoningTokens);
            if (ModelPricing.Estimate(model?.Model, usage, model?.Provider) is { } estimate) cost = (cost ?? 0) + estimate;
            if (model is not null)
            {
                var identity = ToModel(model);
                if (!models.Contains(identity)) models.Add(identity);
            }
        }

        return new FrontendUsage(input ?? 0, output ?? 0, total, cached, creation, reasoning,
            cost is null ? null : Math.Round(cost.Value, 6, MidpointRounding.AwayFromZero),
            Models: models.Count == 0 ? null : models.ToArray());
    }

    private static long? Sum(long? total, long? reported) =>
        total is null && reported is null ? null : (total ?? 0) + (reported ?? 0);

    internal static FrontendModelIdentity ToModel(AgentModelIdentity identity) =>
        new(identity.ProfileId.Value, identity.Provider, identity.Model);

    internal static FrontendStructuredInput ToInput(AgentAuthoredInput input) =>
        new(input.Text, input.Context.Select<AgentAuthoredContext, FrontendInputContext>(item => item switch
        {
            AgentAuthoredPlugin itemRef => new FrontendPluginContext(itemRef.Provider, itemRef.Name, itemRef.Reference),
            AgentAuthoredSkill skill => new FrontendSkillContext(skill.Name),
            AgentAuthoredPrompt prompt => new FrontendPromptContext(prompt.ServerId, prompt.Name, prompt.Arguments),
            AgentAuthoredObject attachment => new FrontendObjectContext(attachment.Sha256, attachment.MediaType, attachment.Name),
            _ => throw new InvalidOperationException("Unknown authored context.")
        }).ToArray());

    private static FrontendMessagePart? ToPart(AIContent content)
    {
        return content switch
        {
            TextContent text => new FrontendMessagePart("text", Text: text.Text),
            DataContent data => new FrontendMessagePart("data", Value: ParseJsonData(data.Data.Span)),
            FunctionCallContent call => new FrontendMessagePart(
                "tool_call",
                CallId: call.CallId,
                Name: call.Name,
                Value: SerializeArguments(call.Arguments)),
            FunctionResultContent result => new FrontendMessagePart(
                "tool_result",
                CallId: result.CallId,
                Value: SerializeValue(result.Result)),
            // Provider-hosted tools are executed by the provider; the frontend shows the search
            // that ran (its queries) and the results as an ordinary tool pair so existing
            // rendering applies without a new wire kind.
            WebSearchToolCallContent search => new FrontendMessagePart(
                "tool_call",
                CallId: search.CallId,
                Name: WebSearchToolName,
                Value: SerializeValue(search.Queries)),
            WebSearchToolResultContent searchResult => new FrontendMessagePart(
                "tool_result",
                CallId: searchResult.CallId,
                Value: SerializeSearchResults(searchResult)),
            // Some providers (the OpenAI Responses bridge among them) surface web citations as a
            // stand-alone content item that only carries annotations. They belong to the answer
            // text, so project them as a text part followed by its sources.
            _ when content.Annotations is { Count: > 0 } => new FrontendMessagePart(
                "text",
                Text: string.Empty,
                Value: SerializeCitations(content.Annotations)),
            TextReasoningContent => null,
            UsageContent => null,
            _ => new FrontendMessagePart("unknown")
        };
    }

    /// <summary>Projects citation annotations into {url,title} pairs.</summary>
    private static JsonElement? SerializeCitations(IEnumerable<AIAnnotation> annotations)
    {
        var sources = new List<Dictionary<string, object?>>();
        foreach (var annotation in annotations)
        {
            if (annotation is not CitationAnnotation citation) continue;
            sources.Add(new Dictionary<string, object?>
            {
                ["url"] = citation.Url?.ToString(),
                ["title"] = citation.Title
            });
        }

        return sources.Count == 0 ? null : SerializeValue(sources);
    }

    /// <summary>The provider-neutral name hosted web search content projects onto.</summary>
    internal const string WebSearchToolName = "web_search";

    /// <summary>Projects search results as url/title pairs. The provider's opaque
    /// encrypted_content is deliberately not exposed to the frontend.</summary>
    private static JsonElement? SerializeSearchResults(WebSearchToolResultContent content)
    {
        var results = new List<Dictionary<string, object?>>();
        foreach (var output in content.Outputs ?? [])
        {
            if (output is ErrorContent error)
            {
                results.Add(new Dictionary<string, object?>
                {
                    ["error"] = error.Message
                });
                continue;
            }

            if (output.AdditionalProperties is { } properties &&
                properties.TryGetValue("anthropicRawBlock", out var raw) &&
                raw is JsonElement element)
                AddAnthropicResult(results, element);
        }

        return SerializeValue(results);
    }

    private static void AddAnthropicResult(List<Dictionary<string, object?>> results, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("content", out var items) ||
            items.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in items.EnumerateArray())
        {
            results.Add(new Dictionary<string, object?>
            {
                ["url"] = item.TryGetProperty("url", out var url) ? url.GetString() : null,
                ["title"] = item.TryGetProperty("title", out var title) ? title.GetString() : null
            });
        }
    }

    private static string ToRole(ChatRole role) =>
        role == ChatRole.User ? "user"
        : role == ChatRole.Assistant ? "assistant"
        : role == ChatRole.Tool ? "tool"
        : role == ChatRole.System ? "system"
        : role.Value;

    private static JsonElement ParseJsonData(ReadOnlySpan<byte> data)
    {
        try
        {
            using var document = JsonDocument.Parse(data.ToArray());
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(
                Encoding.UTF8.GetString(data),
                FrontendCoreJsonContext.Default.String);
        }
    }

    private static JsonElement SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return JsonSerializer.SerializeToElement(
                new Dictionary<string, object?>(),
                FrontendCoreJsonContext.Default.DictionaryStringObject);

        var converted = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
            converted[name] = value is JsonElement element ? element.Clone() : value;

        return SerializeArbitrary(converted) ?? EmptyObject();
    }

    private static JsonElement? SerializeValue(object? value)
    {
        if (value is null) return null;
        if (value is JsonElement element) return element.Clone();

        return SerializeArbitrary(value);
    }

    private static JsonElement? SerializeArbitrary(object? value)
    {
        try
        {
            return JsonSerializer.SerializeToElement(value, ObjectTypeInfo);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Unsupported argument shapes degrade to an absent value instead of failing the
            // whole transcript render.
            return null;
        }
    }

    private static JsonElement EmptyObject()
    {
        return JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(),
            FrontendCoreJsonContext.Default.DictionaryStringObject);
    }
}
