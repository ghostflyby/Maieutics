using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.DenoRepl;

namespace Maieutics.Frontend;

/// <summary>Version-one declarative form wire constants.</summary>
internal static class FrontendUiWire
{
    /// <summary>The display mime declarative form announcements use.</summary>
    internal const string ViewMime = "application/vnd.maieutics.form+json";

    /// <summary>The version-one form comm target.</summary>
    internal const string FormTarget = "maieutics.form";

    internal const int FormVersion = 1;
}

/// <summary>One choice option of a <c>choice</c> form field.</summary>
internal sealed record FrontendUiFormChoice(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string Label);

/// <summary>One declarative form field, shared with the SDK data contract.</summary>
internal sealed record FrontendUiFormField(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("type")] string Type = "text",
    [property: JsonPropertyName("choices")]
    IReadOnlyList<FrontendUiFormChoice>? Choices = null,
    [property: JsonPropertyName("required")]
    bool? Required = null,
    [property: JsonPropertyName("placeholder")]
    string? Placeholder = null);

/// <summary>The form state carried on comm_open and in the announcement.</summary>
internal sealed record FrontendUiFormState(
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("fields")] IReadOnlyList<FrontendUiFormField>? Fields = null,
    [property: JsonPropertyName("submitLabel")]
    string? SubmitLabel = null,
    [property: JsonPropertyName("cancelLabel")]
    string? CancelLabel = null,
    [property: JsonPropertyName("values")] Dictionary<string, object?>? Values = null)
{
}

/// <summary>The announcement value inside the <see cref="FrontendUiWire.ViewMime" /> display member.</summary>
internal sealed record FrontendUiFormAnnouncement(
    [property: JsonPropertyName("modelId")]
    string ModelId,
    [property: JsonPropertyName("version")]
    int Version,
    [property: JsonPropertyName("state")] FrontendUiFormState State);

/// <summary>The native uplink dialect: state deltas and one-shot events.</summary>
internal sealed record FrontendUiUplinkPayload(
    [property: JsonPropertyName("method")] string? Method = null,
    [property: JsonPropertyName("state")] Dictionary<string, object?>? State = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("payload")]
    JsonElement? Payload = null);

/// <summary>
///     Handler surface of one kernel-owned form model: submit/cancel arrive as one-shot
///     uplink events; <paramref name="Closed" /> fires when the frontend closes the comm.
/// </summary>
internal sealed record FrontendFormHandlers(
    Func<Dictionary<string, object?>, CancellationToken, ValueTask>? OnSubmit = null,
    Func<CancellationToken, ValueTask>? OnCancel = null,
    Action? Closed = null);

/// <summary>
///     One kernel-owned <c>maieutics/form</c> model (ADR 0038 stage 2): publishes the
///     native comm_open, announces itself as a display-mime presentation frame, routes
///     uplink events, and closes deterministically. State lives kernel-side; the
///     announcement embeds the display-time snapshot for snapshot restores.
/// </summary>
internal sealed class FrontendFormModel : IFrontendKernelCommOwner, IAsyncDisposable
{
    private readonly FrontendCommRouter _router;
    private readonly AgentSessionId _sessionId;
    private readonly FrontendFormHandlers _handlers;
    private readonly string _commId = Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private bool _disposed;

    private FrontendFormModel(
        FrontendCommRouter router,
        AgentSessionId sessionId,
        FrontendFormHandlers handlers)
    {
        _router = router;
        _sessionId = sessionId;
        _handlers = handlers;
    }

    internal string CommId => _commId;

    /// <summary>Uplink routing (kernel-owned): message frames decode through the native
    /// dialect, close releases the model. Unknown shapes are ignored (invariant 18).</summary>
    public async ValueTask OnUplinkAsync(ReplCommMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        switch (message.Kind)
        {
            case ReplCommKind.Message:
            {
                if (message.Data is not { ValueKind: JsonValueKind.Object }) return;
                FrontendUiUplinkPayload? payload;
                try
                {
                    payload = message.Data.Value.Deserialize(FrontendPluginJsonContext.Default.FrontendUiUplinkPayload);
                }
                catch (JsonException)
                {
                    return;
                }

                if (payload is { Method: "event", Name: "submit" })
                {
                    var values = DecodeValues(payload.Payload);
                    if (_handlers.OnSubmit is { } onSubmit)
                    {
                        await onSubmit(values, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (payload is { Method: "event", Name: "cancel" })
                {
                    if (_handlers.OnCancel is { } onCancel)
                    {
                        await onCancel(cancellationToken).ConfigureAwait(false);
                    }
                }

                return;
            }
            case ReplCommKind.Close:
                await DisposeAsync().ConfigureAwait(false);
                return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _handlers.Closed?.Invoke();
        await _router.PublishFromKernelAsync(
            _sessionId.ToString(),
            new ReplCommMessage(ReplCommKind.Close, _commId, null, null, null, []),
            owner: null,
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Creates the model: publishes the comm_open, then the display-mime
    /// announcement on the session's run stream. The form is abandoned (closed) when no
    /// live stream can carry the announcement.</summary>
    internal static async ValueTask<FrontendFormModel?> TryCreateAsync(
        FrontendCommRouter router,
        IFrontendSessionFramePublisher publisher,
        AgentSessionId sessionId,
        FrontendUiFormState state,
        FrontendFormHandlers handlers,
        CancellationToken cancellationToken)
    {
        var model = new FrontendFormModel(router, sessionId, handlers);
        var open = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["state"] = state },
            FrontendPluginJsonContext.Default.DictionaryStringObject);
        await router.PublishFromKernelAsync(
            sessionId.ToString(),
            new ReplCommMessage(ReplCommKind.Open, model._commId, FrontendUiWire.FormTarget, open, null, []),
            owner: model,
            cancellationToken).ConfigureAwait(false);

        var announcement = new Dictionary<string, object?>
        {
            [FrontendUiWire.ViewMime] = new FrontendUiFormAnnouncement(
                model._commId,
                FrontendUiWire.FormVersion,
                state),
            ["text/plain"] = string.IsNullOrWhiteSpace(state.Title) ? "form" : state.Title,
        };
        var published = publisher.TryPublishPresentation(
            sessionId,
            "repl.display",
            JsonSerializer.SerializeToElement(
                announcement,
                FrontendPluginJsonContext.Default.DictionaryStringObject));
        if (!published)
        {
            // No live run stream to announce on (the run already settled): close the
            // comm we opened and report no model — callers must not hang.
            await model.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        return model;
    }

    private static Dictionary<string, object?> DecodeValues(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } element) return [];
        if (element.TryGetProperty("values", out var values) &&
            values.ValueKind == JsonValueKind.Object)
        {
            var decoded = new Dictionary<string, object?>();
            foreach (var property in values.EnumerateObject())
            {
                decoded[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.TryGetInt64(out var i) ? i : property.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => property.Value.Clone(),
                };
            }

            return decoded;
        }

        return [];
    }
}

/// <summary>
///     Kernel-side producer surface for native form models (ADR 0038 stage 2). Owns no
///     models itself — callers create via <see cref="FrontendFormModel.TryCreateAsync" />
///     and dispose deterministically; this host only centralizes the wiring.
/// </summary>
internal sealed class FrontendFormModelHost(FrontendCommRouter router, IFrontendSessionFramePublisher publisher)
{
    public ValueTask<FrontendFormModel?> TryCreateFormAsync(
        AgentSessionId sessionId,
        FrontendUiFormState state,
        FrontendFormHandlers handlers,
        CancellationToken cancellationToken) =>
        FrontendFormModel.TryCreateAsync(router, publisher, sessionId, state, handlers, cancellationToken);
}

/// <summary>Frontend-owned view of one plugin's surface entry (ADR 0038 stage 4): the
/// composition-root adapter translates the Plugins-side snapshot into this record, so
/// Frontend never references Plugins.</summary>
internal sealed record FrontendPluginSurfaceEntry(
    string Id,
    string Name,
    string ApprovalState,
    FrontendUiFormState? Form,
    string? FormError,
    string? PageUrl,
    string? Scope = null,
    IReadOnlyList<string>? Slots = null,
    bool HasSubmitTool = false);

/// <summary>One host-authenticated SSR module supplied for an approved plugin.</summary>
internal sealed record FrontendPluginSsrFragment(string Name, string Source);

/// <summary>One kernel-issued render permit for an approved SSR fragment.</summary>
internal sealed record FrontendPluginSsrFragmentGrant
{
    internal FrontendPluginSsrFragmentGrant(string token, string source, string renderId)
    {
        Token = token;
        Source = source;
        RenderId = renderId;
    }

    internal string Token { get; }
    internal string Source { get; }
    internal string RenderId { get; }
}

/// <summary>One binary Actor result: void or a binary-graph encoded value.</summary>
internal sealed record FrontendPluginActorResult(string Kind, byte[]? ValueGraph);

/// <summary>The gateway entrance as Frontend may consume it (ADR 0038 stage 4). The
/// gateway seam is wired on the host side; the frontend consumes it through the
/// composed <c>GetHttpGateway</c> surface, so the carried fields are part of the
/// contract even before a reader lands.</summary>
// ReSharper disable NotAccessedPositionalProperty.Global
internal sealed record FrontendPluginGateway(
    string Hostname,
    int Port,
    string Token);
// ReSharper restore NotAccessedPositionalProperty.Global

/// <summary>
///     Plugin-surface seam (ADR 0038 stage 4): the composition root binds this to the
///     plugin host manager, keeping the Plugins→Frontend dependency direction intact.
///     Publish failures are typed producer failures (InvalidOperationException).
/// </summary>
internal interface IFrontendPluginSurface
{
    /// <summary>The live gateway entrance, or null when the host reported none.</summary>
    FrontendPluginGateway? GetHttpGateway();

    /// <summary>Every discovered plugin's surface entry, approval state included.</summary>
    IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces(string? workspaceRoot);

    /// <summary>Awaits workspace overlay readiness and returns every discovered plugin's surface entry.</summary>
    Task<IReadOnlyList<FrontendPluginSurfaceEntry>> GetPluginSurfacesAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        Task.FromResult(GetPluginSurfaces(workspaceRoot));

    /// <summary>Looks up one plugin's surface entry by id after enforcing workspace ownership
    /// and enablement checks.</summary>
    FrontendPluginSurfaceEntry? TryGetPluginSurface(string pluginId, string? workspaceRoot) =>
        GetPluginSurfaces(workspaceRoot).FirstOrDefault(entry =>
            string.Equals(entry.Id, pluginId, StringComparison.Ordinal));

    /// <summary>Awaits workspace overlay readiness and looks up one plugin's surface entry.</summary>
    Task<FrontendPluginSurfaceEntry?> TryGetPluginSurfaceAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        Task.FromResult(TryGetPluginSurface(pluginId, workspaceRoot));

    /// <summary>Returns whether a plugin's HTTP/SSR/actor/form endpoint is accessible under
    /// <paramref name="workspaceRoot" />.</summary>
    bool IsPluginEndpointAccessible(string pluginId, string? workspaceRoot) => true;

    /// <summary>Awaits workspace overlay readiness and checks endpoint accessibility.</summary>
    Task<bool> IsPluginEndpointAccessibleAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        Task.FromResult(IsPluginEndpointAccessible(pluginId, workspaceRoot));

    /// <summary>Reads one declared SSR module for an approved, enabled plugin.</summary>
    Task<FrontendPluginSsrFragment?> GetSsrFragmentAsync(
        string pluginId,
        string fragmentName,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        Task.FromResult<FrontendPluginSsrFragment?>(null);

    /// <summary>Resolves and permits one fragment render, binding its Actor authority.</summary>
    Task<FrontendPluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
        string pluginId,
        string fragmentName,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        Task.FromResult<FrontendPluginSsrFragmentGrant?>(null);

    /// <summary>Revokes the fragment permit when its render ends.</summary>
    ValueTask RevokeSsrFragmentGrantAsync(string token) => ValueTask.CompletedTask;

    /// <summary>Performs one Actor value call under a fragment grant.</summary>
    Task<FrontendPluginActorResult> InvokePluginActorAsync(
        string grantToken,
        string renderId,
        string routePluginId,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        throw new FrontendFailureException("actor_unavailable", "Plugin actor access is unavailable.");

    /// <summary>Publishes the plugin's declarative form into the live session's comm plane.</summary>
    ValueTask PublishUiFormAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken);

    Task<FrontendPluginViewResponse> ChangeViewAsync(string pluginId, string sessionId, string? workspace,
        FrontendPluginViewRequest request, CancellationToken cancellationToken) =>
        throw new FrontendFailureException(FrontendErrors.NotFound, "Plugin views unavailable.");
}

internal interface IFrontendPluginManagement
{
    Task<FrontendPluginStatus[]> GetStatusAsync(string? workspaceRoot, CancellationToken cancellationToken);

    Task<FrontendPluginRecommendation[]> GetRecommendationsAsync(string? workspaceRoot, CancellationToken cancellationToken) =>
        Task.FromResult<FrontendPluginRecommendation[]>([]);
    Task<FrontendPluginDeclaration?> ReviewAsync(string pluginId, string? workspaceRoot, CancellationToken cancellationToken);
    Task ApproveAsync(string pluginId, string fingerprint, string? workspaceRoot, CancellationToken cancellationToken);
    Task RevokeAsync(string pluginId, string? workspaceRoot, CancellationToken cancellationToken);

    /// <summary>Enables or disables plugin contributions host-wide or for one workspace. The
    /// plugin host stays running; all Agent-facing snapshots and hooks are filtered.</summary>
    void SetEnabled(bool enabled, string? workspaceRoot);
}
