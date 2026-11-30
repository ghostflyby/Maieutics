using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

internal sealed class AgentRequestFunctions
{
    internal const string RequestToolName = "request_input";
    internal const string ListToolName = "list_requests";
    internal const string AnswerToolName = "answer_request";
    private const int DefaultTimeoutMs = 120_000;
    private readonly AgentRequestRegistry _registry;

    internal AgentRequestFunctions(AgentRequestRegistry registry, bool humanRequests)
    {
        _registry = registry;
        Tools = new AgentInteractionTools(
            Create((Func<string, JsonElement, AIFunctionArguments, int?, CancellationToken, Task<JsonElement>>)RequestAsync,
                RequestToolName, "Ask your decision maker a question. The schema must be an object with primitive fields. Use ordinary task input only."),
            Create((Func<AIFunctionArguments, long?, JsonElement>)List,
                ListToolName, "List pending schema requests addressed to this run. Follow nextCursor to see more."),
            Create((Func<string, string, AIFunctionArguments, JsonElement?, JsonElement>)Answer,
                AnswerToolName, "Answer a pending schema request. Use accept with an object value, or decline or cancel without a value."),
            humanRequests);
    }

    internal AgentInteractionTools Tools { get; }

    private async Task<JsonElement> RequestAsync(
        string prompt, [Description("A flat object schema with named primitive fields.")] JsonElement schema,
        AIFunctionArguments arguments, int? timeoutMs = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 2_048 || !AgentRequestSchema.IsSupported(schema))
            throw new AgentToolException("invalid_request_schema", "Supply a bounded prompt and a supported object schema.");
        if (timeoutMs is <= 0)
            throw new AgentToolException("invalid_request_timeout", "timeoutMs must be positive.");

        var caller = AgentToolContext.GetRequired(arguments);
        var timeout = TimeSpan.FromMilliseconds(Math.Min(timeoutMs ?? DefaultTimeoutMs, DefaultTimeoutMs));
        if (caller.RemainingRunTime is { } remaining && remaining < timeout)
            timeout = remaining;
        var result = timeout > TimeSpan.Zero
            ? await _registry.RequestAsync(caller, prompt, schema, timeout, cancellationToken).ConfigureAwait(false)
            : new AgentRequestOutcome("cancel");
        return SerializeOutcome(result);
    }

    private JsonElement List(AIFunctionArguments arguments, long? cursor = null)
    {
        var caller = AgentToolContext.GetRequired(arguments);
        if (cursor is < 0)
            throw new AgentToolException("invalid_request_cursor", "Use the cursor returned by list_requests.");
        var pending = _registry.List(caller.RunId, cursor ?? 0);
        var page = new List<AgentSchemaRequest>(pending.Length);
        var result = SerializePage(page, null);
        for (var i = 0; i < pending.Length; i++)
        {
            page.Add(pending[i].Request);
            var candidate = SerializePage(page, i + 1 < pending.Length ? pending[i].Sequence : null);
            if (!Fits(candidate, caller.MaxToolResultBytes)) break;
            result = candidate;
        }
        return result;
    }

    private JsonElement Answer(string requestId, string action, AIFunctionArguments arguments, JsonElement? value = null)
    {
        var caller = AgentToolContext.GetRequired(arguments);
        if (_registry.AnswerRun(caller.RunId, requestId, action, value) is { } failure)
            throw new AgentToolException(failure, "The request could not be answered.");
        return SerializeOutcome(new AgentRequestOutcome(action));
    }

    internal static bool FitsPage(AgentSchemaRequest request, int budget) =>
        Fits(SerializePage([request], long.MaxValue), budget);

    internal static bool FitsOutcome(AgentRequestOutcome outcome, int budget) =>
        Fits(SerializeOutcome(outcome), budget);

    private static JsonElement SerializeOutcome(AgentRequestOutcome outcome) =>
        JsonSerializer.SerializeToElement(outcome, AgentRequestJsonContext.Default.AgentRequestOutcome);

    private static bool Fits(JsonElement value, int budget) =>
        Encoding.UTF8.GetByteCount(ToolJson.CreateSuccessEnvelope(value).GetRawText()) <= budget;

    private static JsonElement SerializePage(IReadOnlyList<AgentSchemaRequest> requests, long? cursor) =>
        JsonSerializer.SerializeToElement(new AgentRequestPage(requests, cursor), AgentRequestJsonContext.Default.AgentRequestPage);

    private static AIFunction Create(Delegate method, string name, string description) =>
        AIFunctionFactory.Create(method, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
            SerializerOptions = AgentRequestJsonContext.Default.Options
        });
}

internal sealed record AgentRequestPage(IReadOnlyList<AgentSchemaRequest> Requests, long? NextCursor);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentRequestOutcome))]
[JsonSerializable(typeof(AgentRequestPage))]
[JsonSerializable(typeof(JsonElement?))]
[JsonSerializable(typeof(int?))]
internal sealed partial class AgentRequestJsonContext : JsonSerializerContext;
