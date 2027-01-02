using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Maieutics.Skills;
using Microsoft.Extensions.Logging;
using static Maieutics.Plugins.PluginHostConnection;

namespace Maieutics.Plugins;

internal sealed class PluginCapabilityDispatcher(
    ILogger logger,
    PluginWorkspaceCapabilities? workspace = null,
    PluginModelCapabilities? modelCapabilities = null,
    PluginSessionCapabilities? sessionCapabilities = null,
    PluginMemoryCapabilities? memoryCapabilities = null,
    PluginCapabilityExecutor? capabilityExecutor = null,
    PluginUiFrameSink? uiFrameSink = null)
{
    private readonly Lock _gate = new();

    /// <summary>The read-only IDE tools `ide.query` may invoke (ADR 0042 decision 8's
    /// read group, as tool names): hover, navigation, symbols, the aggregate and
    /// per-document diagnostics, and the read-only request escape hatch. This copy
    /// exists because Plugins sits below Frontend in the dependency direction; a
    /// Product.Tests sync test pins it against the kernel's IdeFunction names —
    /// keep both lists aligned when the read group changes.</summary>
    internal static readonly IReadOnlySet<string> IdeQueryToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "ide_diagnostics", "ide_hover", "ide_navigate", "ide_document_symbols", "ide_workspace_symbols", "ide_request"
    };

    private static readonly TimeSpan CapabilityCallTimeout = TimeSpan.FromSeconds(30);
    // model.complete enforces up to a 30 s provider budget; the outer call budget leaves
    // room for its typed timeout to reach the worker before this call is cancelled.
    private static readonly TimeSpan ModelCompleteCapabilityCallTimeout = TimeSpan.FromSeconds(35);

    private readonly List<Task> _capabilityCalls = [];

    internal void Dispatch(PluginCapabilityInvocation invocation)
    {
        if (invocation.Envelope.CorrelationId is null) return;

        lock (_gate)
        {
            if (invocation.Generation.IsCancellationRequested) return;
            _capabilityCalls.RemoveAll(static call => call.IsCompleted);
            _capabilityCalls.Add(RunAsync(invocation));
        }
    }

    private async Task RunAsync(PluginCapabilityInvocation invocation)
    {
        var (socket, envelope, generation, owner, receiptOrder) = invocation;
        // Register ownership before entering an executor that may call back into the manager.
        await Task.Yield();
        try
        {
            generation.ThrowIfCancellationRequested();
            await HandleCapabilityInvokeAsync(socket, envelope, generation, owner, receiptOrder).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Capability reply '{CorrelationId}' failed.", envelope.CorrelationId);
        }
    }

    internal async Task DrainAsync(CancellationToken shutdownBudget)
    {
        Task[] draining;
        lock (_gate)
        {
            draining = [.. _capabilityCalls];
            _capabilityCalls.Clear();
        }

        try
        {
            await Task.WhenAll(draining).WaitAsync(shutdownBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownBudget.IsCancellationRequested)
        {
            logger.LogWarning("Plugin capability calls exceeded the host shutdown budget.");
        }
    }

    /// <summary>Serves one <c>capability.invoke</c> from the plugin host: the catalog gate
    /// (core-predefined capabilities only), the per-plugin grant gate (manifest-declared,
    /// deny-by-default), then the bound kernel executor. Replies echo the envelope's
    /// correlationId on the host connection.</summary>
    private async Task HandleCapabilityInvokeAsync(WebSocket socket, ReplEnvelope envelope, CancellationToken generation,
        PluginHostManager owner, long receiptOrder)
    {
        if (envelope.CorrelationId is null) return;
        Task PushCapabilityErrorAsync(
            WebSocket replySocket,
            string correlationId,
            string code,
            string message,
            CancellationToken cancellationToken) =>
            PushCapabilityReplyAsync(
                replySocket,
                new ReplEnvelope(
                    EnvelopeVersion,
                    ReplMessageType.CapabilityError,
                    correlationId,
                    JsonSerializer.SerializeToElement(
                        new BusErrorPayload(code, message),
                        ReplControlJsonContext.Default.BusErrorPayload)),
                cancellationToken);

        Task PushCapabilityReplyAsync(
            WebSocket replySocket,
            ReplEnvelope replyEnvelope,
            CancellationToken cancellationToken) =>
            owner.SendCapabilityReplyAsync(replySocket, replyEnvelope, cancellationToken);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(generation);
        budget.CancelAfter(CapabilityCallTimeout);
        try
        {
            var request = ParsePayload<CapabilityInvokePayload>(envelope);
            if (request?.Capability == ReplCapabilityName.ModelComplete)
                budget.CancelAfter(ModelCompleteCapabilityCallTimeout);
            if (request is null ||
                string.IsNullOrWhiteSpace(request.PluginId) ||
                string.IsNullOrWhiteSpace(request.Capability))
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "invalid_capability_invoke",
                    "The capability.invoke payload requires a pluginId, a capability, and a payload.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            if (!PluginCapabilityCatalog.Contains(request.Capability))
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "capability_unknown",
                    $"Capability '{request.Capability}' is not in the kernel capability catalog.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            if (!owner.IsCapabilityGranted(request.PluginId, request.Capability))
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "capability_denied",
                    $"Plugin '{request.PluginId}' has not declared capability '{request.Capability}'.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            if (request.Payload is not { } payload)
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "invalid_capability_invoke",
                    "The capability.invoke payload requires a capability payload object.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            var pluginWorkspaceRoot = owner.GetPluginWorkspaceRoot(request.PluginId);

            if (request.Capability == ReplCapabilityName.WorkspaceRead)
            {
                if (workspace is not { } workspaceCapabilities)
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "capability_unavailable",
                        "The kernel workspace capability is not available.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                try
                {
                    var workspaceResult = await workspaceCapabilities
                        .ExecuteAsync(request.PluginId, payload, budget.Token, pluginWorkspaceRoot)
                        .ConfigureAwait(false);
                    await PushCapabilityReplyAsync(
                        socket,
                        new ReplEnvelope(
                            envelope.Version,
                            ReplMessageType.CapabilityResult,
                            envelope.CorrelationId,
                            JsonSerializer.SerializeToElement(
                                new CapabilityResultPayload(workspaceResult),
                                ReplControlJsonContext.Default.CapabilityResultPayload)),
                        budget.Token).ConfigureAwait(false);
                }
                catch (PluginCapabilityException exception)
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        exception.Code,
                        exception.Message,
                        budget.Token).ConfigureAwait(false);
                }

                return;
            }

            if (request.Capability is ReplCapabilityName.ModelComplete
                or ReplCapabilityName.SessionRead
                or ReplCapabilityName.MemoryRead
                or ReplCapabilityName.MemoryWrite)
            {
                try
                {
                    var capabilityResult = request.Capability switch
                    {
                        ReplCapabilityName.ModelComplete when modelCapabilities is { } model =>
                            await model.ExecuteAsync(request.PluginId, payload, budget.Token).ConfigureAwait(false),
                        ReplCapabilityName.SessionRead when sessionCapabilities is { } session =>
                            session.Execute(request.PluginId, payload, pluginWorkspaceRoot),
                        ReplCapabilityName.MemoryRead when memoryCapabilities is { } memory =>
                            memory.Execute(request.PluginId, write: false, payload, pluginWorkspaceRoot),
                        ReplCapabilityName.MemoryWrite when memoryCapabilities is { } memory =>
                            memory.Execute(request.PluginId, write: true, payload, pluginWorkspaceRoot),
                        _ => throw new PluginCapabilityException(
                            "capability_unavailable", "The kernel companion capability is not available.")
                    };
                    await PushCapabilityReplyAsync(
                        socket,
                        new ReplEnvelope(
                            envelope.Version,
                            ReplMessageType.CapabilityResult,
                            envelope.CorrelationId,
                            JsonSerializer.SerializeToElement(
                                new CapabilityResultPayload(capabilityResult),
                                ReplControlJsonContext.Default.CapabilityResultPayload)),
                        budget.Token).ConfigureAwait(false);
                }
                catch (PluginCapabilityException exception)
                {
                    await PushCapabilityErrorAsync(
                        socket, envelope.CorrelationId, exception.Code, exception.Message, budget.Token)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (request.Capability == ReplCapabilityName.UiModels)
            {
                // Plugin-owned UI models (ADR 0038 stage 3): the frame routes to the
                // composition-root sink (the comm plane lives in Frontend, which Plugins
                // must not reference). Invalid frames answer before the sink runs.
                var frame = JsonSerializer.Deserialize(
                    payload.GetRawText(),
                    ReplControlJsonContext.Default.PluginUiFramePayload);
                if (frame is null ||
                    string.IsNullOrWhiteSpace(frame.CommId) ||
                    (frame.Kind != "open" && frame.Kind != "message" && frame.Kind != "close") ||
                    (frame.Kind == "open" && frame.TargetName != "maieutics.form"))
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "invalid_capability_invoke",
                        "The ui.models payload requires a kind (open|message|close), a commId, and targetName maieutics.form on open.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                if (uiFrameSink is null)
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "capability_unavailable",
                        "The kernel UI frame sink is not available.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await uiFrameSink(request.PluginId, frame, owner.OverlayWorkspaceRoot, budget.Token)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException exception)
                {
                    // Typed producer failures (no active session, unknown family, …).
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "ui_frame_rejected",
                        exception.Message,
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                await PushCapabilityReplyAsync(
                    socket,
                    new ReplEnvelope(
                        envelope.Version,
                        ReplMessageType.CapabilityResult,
                        envelope.CorrelationId,
                        JsonSerializer.SerializeToElement(
                            new CapabilityResultPayload(
                                JsonDocument.Parse("{\"status\":\"ok\"}").RootElement.Clone()),
                            ReplControlJsonContext.Default.CapabilityResultPayload)),
                    budget.Token).ConfigureAwait(false);
                return;
            }

            var publisher = ContributionKindCatalog.ByPublishCapability(request.Capability);
            if (publisher is PermissionProfileContributionKind)
            {
                if (!owner.TryPublishPermissionProfiles(socket, request.PluginId, payload, receiptOrder))
                {
                    await PushCapabilityErrorAsync(socket, envelope.CorrelationId, "invalid_capability_invoke",
                        "Expected approved dynamic permission names and a visible workspace.", budget.Token)
                        .ConfigureAwait(false);
                    return;
                }

                await PushCapabilityReplyAsync(socket, new ReplEnvelope(envelope.Version,
                    ReplMessageType.CapabilityResult, envelope.CorrelationId,
                    JsonSerializer.SerializeToElement(new CapabilityResultPayload(JsonElement.Parse("true")),
                        ReplControlJsonContext.Default.CapabilityResultPayload)),
                    budget.Token).ConfigureAwait(false);
                return;
            }

            if (publisher is { KindName: SkillsContributionKind.ExtensionKind })
            {
                // Plugin skill publication (ADR 0039 stage 3): the payload is the
                // replacement set for the plugin's published part — the same entry shape
                // and bounds a generator returns; an empty array clears it. The publish
                // capability routes through the kind contract; a future publish-capable
                // kind joins by declaring its own capability name.
                if (SkillsContributionDelivery.ParseGeneratedSkills(
                        payload, SkillSource.PluginPublished) is not { } published)
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "invalid_capability_invoke",
                        "The skills.publish payload must be an array of {name, description, body?} entries.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                var publishedCount = owner.PublishPluginSkills(request.PluginId, published);
                if (publishedCount is null)
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "capability_unavailable",
                        "The kernel skill catalog is not available.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                await PushCapabilityReplyAsync(
                    socket,
                    new ReplEnvelope(
                        envelope.Version,
                        ReplMessageType.CapabilityResult,
                        envelope.CorrelationId,
                        JsonSerializer.SerializeToElement(
                            new CapabilityResultPayload(
                                JsonDocument.Parse($"{{\"status\":\"ok\",\"published\":{publishedCount}}}")
                                    .RootElement.Clone()),
                            ReplControlJsonContext.Default.CapabilityResultPayload)),
                    budget.Token).ConfigureAwait(false);
                return;
            }

            var executor = capabilityExecutor;
            if (executor is null)
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "capability_unavailable",
                    "The kernel capability executor is not available.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            // ide.query (ADR 0042 stage D): the payload is a tools.invoke shape
            // narrowed to the read-only IDE tools — writes are unreachable through
            // this capability by construction.
            if (request.Capability == ReplCapabilityName.IdeQuery)
            {
                var query = JsonSerializer.Deserialize(
                    payload.GetRawText(),
                    ReplControlJsonContext.Default.ToolInvokePayload);
                if (query is null ||
                    string.IsNullOrWhiteSpace(query.Tool) ||
                    query.Arguments.ValueKind != JsonValueKind.Object ||
                    !IdeQueryToolNames.Contains(query.Tool))
                {
                    await PushCapabilityErrorAsync(
                        socket,
                        envelope.CorrelationId,
                        "invalid_capability_invoke",
                        "The ide.query payload requires one of the read-only IDE tools: " +
                        string.Join(", ", IdeQueryToolNames) + " — with object arguments.",
                        budget.Token).ConfigureAwait(false);
                    return;
                }

                var queryResult = await executor(query.Tool, query.Arguments, budget.Token).ConfigureAwait(false);
                await PushCapabilityReplyAsync(
                    socket,
                    new ReplEnvelope(
                        envelope.Version,
                        ReplMessageType.CapabilityResult,
                        envelope.CorrelationId,
                        JsonSerializer.SerializeToElement(
                            new CapabilityResultPayload(queryResult),
                            ReplControlJsonContext.Default.CapabilityResultPayload)),
                    budget.Token).ConfigureAwait(false);
                return;
            }

            // Only the catalogued shape is accepted; today that is tools.invoke.
            var invoke = JsonSerializer.Deserialize(
                payload.GetRawText(),
                ReplControlJsonContext.Default.ToolInvokePayload);
            if (invoke is null ||
                string.IsNullOrWhiteSpace(invoke.Tool) ||
                invoke.Arguments.ValueKind != JsonValueKind.Object)
            {
                await PushCapabilityErrorAsync(
                    socket,
                    envelope.CorrelationId,
                    "invalid_capability_invoke",
                    "The tools.invoke payload requires a tool name and object arguments.",
                    budget.Token).ConfigureAwait(false);
                return;
            }

            var result = await executor(invoke.Tool, invoke.Arguments, budget.Token).ConfigureAwait(false);
            await PushCapabilityReplyAsync(
                socket,
                new ReplEnvelope(
                    envelope.Version,
                    ReplMessageType.CapabilityResult,
                    envelope.CorrelationId,
                    JsonSerializer.SerializeToElement(
                        new CapabilityResultPayload(result),
                        ReplControlJsonContext.Default.CapabilityResultPayload)),
                budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            logger.LogWarning("Capability invoke '{CorrelationId}' exceeded its budget.", envelope.CorrelationId);
            // The budget is spent, so the timeout reply rides the host lifetime only (still
            // bounded: StopCoreAsync drains tracked calls under one total budget).
            await PushCapabilityErrorAsync(
                socket,
                envelope.CorrelationId,
                "capability_timeout",
                "The capability call did not settle within its budget.",
                generation).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Capability invoke '{CorrelationId}' failed.", envelope.CorrelationId);
            await PushCapabilityErrorAsync(
                socket,
                envelope.CorrelationId,
                "capability_failed",
                "The capability call failed.",
                budget.Token).ConfigureAwait(false);
        }
    }
}
