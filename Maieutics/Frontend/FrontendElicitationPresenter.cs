using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics.Frontend;

/// <summary>Publishes one session-scoped presentation frame onto the session's current run
/// stream. Implemented by <see cref="FrontendSessionService" />; the elicitation presenter
/// depends on this seam only, so attribution and frame delivery stay decoupled.</summary>
internal interface IFrontendSessionFramePublisher
{
    /// <summary>Publishes an unsequenced presentation frame on the session's latest run
    /// stream; false when the session has no live stream.</summary>
    bool TryPublishPresentation(AgentSessionId sessionId, string type, JsonElement data);
}

/// <summary>Shows MCP elicitation requests as <c>input.request</c> frames on the attributed
/// session's stream and completes them through the shared input endpoint (ADR 0029 decision
/// 3). Answers carry the terminal action plus a JSON object of field values for accept.
/// When the request carries a schema, a live <c>maieutics/form</c> model rides the comm
/// plane alongside (ADR 0038 stage 2): submitting the form answers the elicitation
/// directly; the input.request frame remains the fallback for comm-less frontends.</summary>
internal sealed class FrontendElicitationPresenter(
    IFrontendSessionFramePublisher publisher,
    FrontendFormModelHost formHost, AgentRequestRegistry? requests = null)
    : IMcpElicitationPresenter
{
    /// <summary>The maximum number of form fields derived from one elicitation schema.</summary>
    private const int MaxFormFields = 16;

    private readonly AgentRequestRegistry _requests = requests ?? new AgentRequestRegistry();
    internal const string RequestIdPrefix = "elicit-";

    public async ValueTask<McpElicitationAnswer> PresentAsync(
        McpElicitationRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timeout = request.Timeout ?? TimeSpan.FromSeconds(120);
        if (request.Caller is { } caller)
        {
            if (!caller.SchemaRequestsEnabled || (caller.RemainingRunTime is { } remaining && remaining <= TimeSpan.Zero))
                return new McpElicitationAnswer("cancel", null);
            if (caller.RemainingRunTime is { } budget && budget < timeout) timeout = budget;
            if (caller.ParentRun is not null)
            {
                if (request.Password || request.Schema is not { } schema || !AgentRequestSchema.IsSupported(schema))
                    return new McpElicitationAnswer("cancel", null);
                var result = await _requests.RequestAsync(caller, request.Message, schema, timeout,
                    cancellationToken, kind: "elicitation", serverId: request.ServerId).ConfigureAwait(false);
                return new McpElicitationAnswer(result.Outcome, result.Value?.GetRawText());
            }
        }

        var session = new AgentSessionId(Guid.ParseExact(request.SessionId, "N"));
        var id = RequestIdPrefix + Guid.NewGuid().ToString("N");
        var input = new AgentSchemaRequest(id, request.Message, request.Schema, null,
            Kind: "elicitation", ServerId: request.ServerId, Password: request.Password);
        try
        {
            var answer = await _requests.RequestHumanAsync(session, request.Caller?.RunId, input, timeout,
                cancellationToken, OpenLegacyAsync).ConfigureAwait(false);
            if (answer.Outcome is "decline" or "cancel")
                return new McpElicitationAnswer(answer.Outcome, null);
            if (answer.RawValue is not { } raw) return new McpElicitationAnswer("cancel", null);

            using var document = JsonDocument.Parse(raw);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? new McpElicitationAnswer("accept", document.RootElement.GetRawText())
                : new McpElicitationAnswer("cancel", null);
        }
        catch (JsonException)
        {
            return new McpElicitationAnswer("cancel", null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new McpElicitationAnswer("cancel", null);
        }

        async ValueTask<HumanPresentation> OpenLegacyAsync(CancellationToken token)
        {
            if (!publisher.TryPublishPresentation(session, "input.request", JsonSerializer.SerializeToElement(
                    FrontendInputProjection.Request(input with { Scoped = false }),
                    FrontendJsonContext.Default.FrontendInputRequest)))
                return new HumanPresentation(false);

            var fields = DeriveFormFields(request);
            if (fields.Count == 0) return new HumanPresentation(true);
            var form = await formHost.TryCreateFormAsync(session,
                new FrontendUiFormState(Title: request.Message, Fields: fields, SubmitLabel: "Submit", CancelLabel: "Decline"),
                new FrontendFormHandlers(
                    OnSubmit: (values, _) =>
                    {
                        _requests.AnswerLegacy(id, "accept", JsonSerializer.Serialize(
                            values, FrontendJsonContext.Default.DictionaryStringObject));
                        return ValueTask.CompletedTask;
                    },
                    OnCancel: _ =>
                    {
                        _requests.AnswerLegacy(id, "decline", "");
                        return ValueTask.CompletedTask;
                    }), token).ConfigureAwait(false);
            return new HumanPresentation(true, form);
        }
    }

    /// <summary>Derives bounded form fields from the elicitation schema (untrusted input):
    /// string/number/boolean/enum properties map to the form's field types; anything the
    /// form cannot express is skipped rather than guessed.</summary>
    private static IReadOnlyList<FrontendUiFormField> DeriveFormFields(McpElicitationRequest request)
    {
        if (request.Schema is not { ValueKind: JsonValueKind.Object } schema) return [];
        if (!schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        HashSet<string>? required = null;
        if (schema.TryGetProperty("required", out var requiredList) &&
            requiredList.ValueKind == JsonValueKind.Array)
        {
            required = [];
            foreach (var entry in requiredList.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    required.Add(entry.GetString()!);
                }
            }
        }

        var fields = new List<FrontendUiFormField>();
        foreach (var property in properties.EnumerateObject())
        {
            if (fields.Count >= MaxFormFields) break;
            if (property.Value.ValueKind != JsonValueKind.Object) continue;
            var definition = property.Value;
            definition.TryGetProperty("type", out var typeElement);
            var type = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;

            definition.TryGetProperty("title", out var titleElement);
            var label = titleElement.ValueKind == JsonValueKind.String ? titleElement.GetString() : null;

            FrontendUiFormField? field = null;
            if (definition.TryGetProperty("enum", out var enumElement) &&
                enumElement.ValueKind == JsonValueKind.Array)
            {
                var choices = new List<FrontendUiFormChoice>();
                foreach (var option in enumElement.EnumerateArray())
                {
                    var text = option.ValueKind switch
                    {
                        JsonValueKind.String => option.GetString(),
                        JsonValueKind.Number => option.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => null,
                    };
                    if (text is not null) choices.Add(new FrontendUiFormChoice(text, text));
                }

                if (choices.Count > 0)
                {
                    field = new FrontendUiFormField(
                        property.Name,
                        label,
                        "choice",
                        choices,
                        required?.Contains(property.Name) == true);
                }
            }
            else
            {
                var formType = type switch
                {
                    "integer" or "number" => "number",
                    "boolean" => "boolean",
                    "string" => request.Password ? "password" : "text",
                    _ => null,
                };
                if (formType is not null)
                {
                    field = new FrontendUiFormField(
                        property.Name,
                        label,
                        formType,
                        null,
                        required?.Contains(property.Name) == true);
                }
            }

            if (field is not null) fields.Add(field);
        }

        return fields;
    }

    public bool TryCompleteInput(string requestId, string? action, string value) =>
        requestId.StartsWith(RequestIdPrefix, StringComparison.Ordinal) &&
        _requests.AnswerLegacy(requestId, action ?? "accept", value);
}

/// <summary>Deferred composition wrapper: MaieuticsRuntimeConfiguration needs an
/// IMcpElicitationPresenter at construction time, but the real presenter depends on
/// FrontendSessionService, which depends back on the runtime configuration. Deferring the
/// resolution to first use breaks that construction cycle; every caller resolves lazily
/// per elicitation, long after composition has settled.</summary>
internal sealed class DeferredElicitationPresenter(IServiceProvider services) : IMcpElicitationPresenter
{
    public ValueTask<McpElicitationAnswer> PresentAsync(
        McpElicitationRequest request,
        CancellationToken cancellationToken)
    {
        return services.GetRequiredService<FrontendElicitationPresenter>()
            .PresentAsync(request, cancellationToken);
    }
}
