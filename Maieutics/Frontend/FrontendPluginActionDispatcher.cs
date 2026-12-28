using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>One interactive gesture emitted by an inline presenter component.</summary>
internal sealed record FrontendPluginActionRequest(
    [property: JsonPropertyName("pluginId")] string? PluginId,
    [property: JsonPropertyName("presenterName")] string? PresenterName,
    [property: JsonPropertyName("commId")] string? CommId,
    [property: JsonPropertyName("transcriptCallId")] string? TranscriptCallId,
    [property: JsonPropertyName("actionName")] string? ActionName,
    [property: JsonPropertyName("payload")] JsonElement? Payload);

/// <summary>The typed result of one kernel-dispatched presenter action.</summary>
internal sealed record FrontendPluginActionResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("value")] JsonElement? Value = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("auditId")] string? AuditId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendPluginActionRequest))]
[JsonSerializable(typeof(FrontendPluginActionResult))]
internal sealed partial class FrontendPluginActionJsonContext : JsonSerializerContext;

/// <summary>
///     Kernel-owned dispatcher for interactive presenter actions. Owns session binding,
///     plugin approval checks, tool-policy hooks, the approval gate, execution, post hooks,
///     and structured audit logging without forwarding into the REPL capability callback.
/// </summary>
internal sealed class FrontendPluginActionDispatcher(
    MaieuticsAgentSessionManager sessions,
    PluginHostManager pluginHosts,
    ILogger<FrontendPluginActionDispatcher> logger)
{
    private const int MaximumPayloadBytes = 131_072;
    private static readonly JsonElement AcknowledgedResult = ParseResult("""{"acknowledged":true}""");
    private static readonly JsonElement EmptyArguments = ParseResult("{}");

    internal async Task<FrontendPluginActionResult> DispatchAsync(
        string sessionId,
        FrontendPluginActionRequest request,
        CancellationToken cancellationToken)
    {
        var auditId = Guid.NewGuid().ToString("N");
        if (!AgentSessionId.TryParse(sessionId, out var owner))
            return Fail("session_not_found", "No stored session matches this id.", auditId);
        if (string.IsNullOrWhiteSpace(request.PluginId) || request.PluginId.Length > 128 ||
            string.IsNullOrWhiteSpace(request.PresenterName) || request.PresenterName.Length > 64 ||
            string.IsNullOrWhiteSpace(request.ActionName) || request.ActionName.Length > 64 ||
            request.CommId is { Length: > 128 } || request.TranscriptCallId is { Length: > 128 } ||
            request.Payload is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
            return Fail("plugin_action_revoked", "The presenter action is invalid.", auditId);

        var workspaceRoot = pluginHosts.TryResolveSessionWorkspaceRoot(owner);
        if (!IsActionDeclared(request, workspaceRoot))
            return Fail("plugin_action_revoked", "The presenter action is not declared by an active plugin.", auditId);

        IAgentRunProfileLease lease;
        try
        {
            lease = await sessions.AcquireSessionProfileAsync(owner, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentSessionNotFoundException)
        {
            return Fail("session_not_found", "No stored session matches this id.", auditId);
        }

        await using (lease)
        {
            if (!IsActionDeclared(request, workspaceRoot))
                return Fail("plugin_action_revoked", "The presenter action was revoked.", auditId);
            var action = ResolveAction(request, workspaceRoot);
            if (action?.Tool is null)
                return new FrontendPluginActionResult(true, AcknowledgedResult.Clone(), AuditId: auditId);

            var profile = lease.Profile;
            var options = profile.Options;
            var function = profile.Tools.FirstOrDefault(tool =>
                string.Equals(tool.Name, action.Tool, StringComparison.Ordinal));
            if (function is null)
                return Fail("tool_denied", $"Tool '{action.Tool}' is not available in this session.", auditId);
            var arguments = request.Payload is { ValueKind: JsonValueKind.Object } payload
                ? payload.Clone()
                : EmptyArguments.Clone();
            if (System.Text.Encoding.UTF8.GetByteCount(arguments.GetRawText()) > MaximumPayloadBytes)
                return Fail("tool_denied", "The action payload is too large.", auditId);

            var callId = AgentToolCallId.Create();
            var runId = AgentRunId.Create();
            var classification = AgentToolClassification.Resolve(function, arguments);
            var lifecycleRequest = new AgentLifecycleEvent(
                "tool.before", owner.Value, runId.Value, CallId: callId.Value,
                Tool: function.Name, Arguments: arguments.Clone());
            var preDecision = await AgentSession.EvaluateToolPreInvokeAsync(
                options.ToolPreInvoke, lifecycleRequest, cancellationToken).ConfigureAwait(false);
            if (preDecision.Action == AgentToolPreInvokeAction.Deny)
            {
                Audit(owner, request, function.Name, "denied", auditId);
                return Fail("tool_denied", preDecision.Reason ?? "The tool call was denied by a policy hook.", auditId);
            }
            var escalation = preDecision.Action == AgentToolPreInvokeAction.RequireApproval
                ? preDecision.Reason ?? "A tool policy hook requires approval."
                : null;
            if (options.ToolApproval is { } approval)
            {
                var requires = approval.Policy.RequiresApproval(function.Name, classification, out var reason);
                if (requires || escalation is not null)
                {
                    var scope = approval.Memory is null
                        ? null
                        : AgentToolApprovalScope.Resolve(function, arguments, owner);
                    if (escalation is null && scope is not null &&
                        approval.Memory?.IsAllowed(owner, function.Name, classification, scope) == true)
                    {
                        // Remembered allowance.
                    }
                    else
                    {
                        var decision = await approval.Gate.RequestApprovalAsync(
                            new AgentToolApprovalRequest(owner, runId, callId, function.Name,
                                arguments.Clone(), classification, escalation ?? reason)
                            {
                                Scope = scope,
                                Escalated = escalation is not null
                            }, cancellationToken).ConfigureAwait(false);
                        if (!decision.Approved)
                        {
                            Audit(owner, request, function.Name, "denied", auditId);
                            return Fail("tool_denied", decision.Reason, auditId);
                        }
                        if (decision.AlwaysAllow && scope is not null)
                            approval.Memory?.AllowAlways(owner, function.Name, classification, scope);
                    }
                }
            }
            else if (escalation is not null)
            {
                Audit(owner, request, function.Name, "denied", auditId);
                return Fail("tool_denied", "A tool policy hook requires approval, but no approval gate is available.", auditId);
            }

            var context = new AgentToolContext(owner, runId, callId, static (_, _) => ValueTask.CompletedTask);
            var invocation = new AIFunctionArguments(arguments.EnumerateObject()
                    .ToDictionary(static property => property.Name,
                        static property => (object?)property.Value.Clone()))
            {
                Context = new Dictionary<object, object?> { [typeof(AgentToolContext)] = context }
            };
            JsonElement envelope;
            try
            {
                var result = await function.InvokeAsync(invocation, cancellationToken).ConfigureAwait(false);
                envelope = result switch
                {
                    null => ToolJson.CreateSuccessEnvelope(null),
                    JsonElement element => ToolJson.CreateSuccessEnvelope(element),
                    _ => ToolJson.CreateFailureEnvelope("tool_failed", "The tool returned an unsupported value.")
                };
            }
            catch (AgentToolException exception)
            {
                envelope = ToolJson.CreateFailureEnvelope(exception.Code, exception.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Audit(owner, request, function.Name, "cancelled", auditId);
                throw;
            }
            catch (Exception)
            {
                envelope = ToolJson.CreateFailureEnvelope("tool_failed", "The action tool failed.");
            }
            if (options.ToolPostInvokeTransform is { } transform)
            {
                var transformStatus = AgentToolPostInvokeValidation.StatusOf(envelope) == "ok"
                    ? "succeeded"
                    : "failed";
                try
                {
                    var decision = await transform(
                        new AgentToolPostInvokeTransformRequest(
                            owner, runId, callId, callId.ToString(), function.Name,
                            arguments.Clone(), transformStatus, envelope.Clone()),
                        cancellationToken).ConfigureAwait(false) ?? AgentToolPostInvokeTransformDecision.Keep;
                    if (decision.Action == AgentToolPostInvokeTransformAction.Replace &&
                        decision.Result is { } replacement &&
                        AgentToolPostInvokeValidation.IsValidReplacement(envelope, replacement, out _))
                        envelope = replacement.Clone();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // A failing transform degrades to the untransformed envelope, matching the Agent loop.
                }
            }
            var status = AgentToolPostInvokeValidation.StatusOf(envelope) == "ok"
                ? "succeeded"
                : "failed";
            if (options.Lifecycle is { } observer)
            {
                try
                {
                    await observer(new AgentLifecycleEvent(
                        "tool.after", owner.Value, runId.Value, status, callId.Value,
                        function.Name, arguments.Clone(), envelope.Clone()), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Post-invoke observation failures never fail an already-completed action.
                }
            }
            var success = envelope.TryGetProperty("status", out var statusElement) &&
                statusElement.ValueKind == JsonValueKind.String &&
                statusElement.GetString() == "ok";
            var envelopeStatus = envelope.TryGetProperty("status", out var statusValue) &&
                statusValue.ValueKind == JsonValueKind.String ? statusValue.GetString() : null;
            Audit(owner, request, function.Name, success ? "allowed" : envelopeStatus ?? "failed", auditId);
            if (success)
            {
                var value = envelope.TryGetProperty("value", out var resultValue)
                    ? resultValue.Clone()
                    : (JsonElement?)null;
                return new FrontendPluginActionResult(true, value, AuditId: auditId);
            }
            var code = envelope.TryGetProperty("code", out var codeElement) &&
                codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString() ?? "tool_failed" : "tool_failed";
            var message = envelope.TryGetProperty("message", out var messageElement) &&
                messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? "The action tool failed." : "The action tool failed.";
            return Fail(code, message, auditId);
        }
    }

    private static JsonElement ParseResult(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private FrontendPluginActionResult Fail(string code, string message, string auditId) =>
        new(false, Code: code, Message: message, AuditId: auditId);

    private bool IsActionDeclared(FrontendPluginActionRequest request, string? workspaceRoot)
    {
        var pluginId = request.PluginId ?? string.Empty;
        var presenterName = request.PresenterName ?? string.Empty;
        foreach (var presenter in pluginHosts.SnapshotToolPresenters(workspaceRoot))
            if (presenter.PluginId == pluginId && presenter.Presenter.Name == presenterName)
                return presenter.Presenter.Actions.Any(action => action.Name == request.ActionName);
        foreach (var presenter in pluginHosts.SnapshotArtifactPresenters(workspaceRoot))
            if (presenter.PluginId == pluginId && presenter.Presenter.Name == presenterName)
                return presenter.Presenter.Actions.Any(action => action.Name == request.ActionName);
        return false;
    }

    private PluginPresenterActionDescriptor? ResolveAction(
        FrontendPluginActionRequest request, string? workspaceRoot)
    {
        foreach (var presenter in pluginHosts.SnapshotToolPresenters(workspaceRoot))
            if (presenter.PluginId == request.PluginId && presenter.Presenter.Name == request.PresenterName)
                return presenter.Presenter.Actions.FirstOrDefault(action => action.Name == request.ActionName);
        foreach (var presenter in pluginHosts.SnapshotArtifactPresenters(workspaceRoot))
            if (presenter.PluginId == request.PluginId && presenter.Presenter.Name == request.PresenterName)
                return presenter.Presenter.Actions.FirstOrDefault(action => action.Name == request.ActionName);
        return null;
    }

    private void Audit(AgentSessionId sessionId, FrontendPluginActionRequest request,
        string toolName, string outcome, string auditId)
    {
        logger.LogInformation(
            "Plugin presenter action {AuditId}: session={SessionId} plugin={PluginId} presenter={PresenterName} action={ActionName} tool={ToolName} outcome={Outcome}.",
            auditId, sessionId.Value.ToString("N"), request.PluginId, request.PresenterName,
            request.ActionName, toolName, outcome);
    }
}
