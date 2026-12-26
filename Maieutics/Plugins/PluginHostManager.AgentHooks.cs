using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    internal AgentLifecycleHook? CaptureAgentHooks() => ForWorkspace(null).CaptureAgentHooks();

    private AgentLifecycleHook? CaptureAgentHooksCore(string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return null;
            var hooks = _contributions.ExportsFor(ReplExtensionPointName.AgentToolPostInvoke,
                    ReplExtensionPointName.SessionLifecycle)
                .Where(hook => IsPluginVisibleToWorkspaceLock(hook.Registration.PluginId, workspaceRoot))
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (notification, cancellationToken) =>
            {
                var point = notification.Event switch
                {
                    "tool.after" => ReplExtensionPointName.AgentToolPostInvoke,
                    "created" or "resumed" or "forked" or "turn.beforeSubmit" or "turn.completed"
                        or "subagent.started" or "subagent.settled" or "compaction.before" or "compaction.after"
                        => ReplExtensionPointName.SessionLifecycle,
                    _ => null
                };
                if (point is null) return true;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                foreach (var hook in hooks)
                {
                    var registration = hook.Registration;
                    if (registration.ExtensionPoint != point) continue;
                    if (registration.ExtensionPoint == ReplExtensionPointName.AgentToolPostInvoke &&
                        hook.Descriptor.ContentAccess.CanTransformToolResult) continue;
                    var id = registration.PluginId;
                    var payload = hook.Descriptor.ContentAccess.CanReadToolContent
                        ? notification : notification with { Arguments = null, Result = null };
                    if (point is ReplExtensionPointName.AgentToolPreInvoke or ReplExtensionPointName.AgentToolPostInvoke)
                        payload = payload with { Options = ResolveOptions(id) };
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var request = JsonSerializer.SerializeToElement(payload, AgentHookJsonContext.Default.AgentLifecycleEvent);
                        var response = await _invocations.InvokeExportAsync(hook, request, budget.Token).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (response is not { } outcome) continue;
                        if (outcome.IsError)
                            _logger.LogWarning("Agent hook {Point} failed for plugin {PluginId}.", point, id);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        if (!_invocations.IsCurrent(hook)) continue;
                        _logger.LogWarning("Agent hook {Point} unavailable for plugin {PluginId}.", point, id);
                        if (timeout.IsCancellationRequested) return false;
                    }
                }

                return true;
            };
        }
    }

    internal AgentTurnStopHook? CaptureTurnStopHook() => ForWorkspace(null).CaptureTurnStopHook();

    private AgentTurnStopHook? CaptureTurnStopHookCore(string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return null;
            var hooks = _contributions.ExportsFor(ReplExtensionPointName.TurnStop)
                .Where(hook => IsPluginVisibleToWorkspaceLock(hook.Registration.PluginId, workspaceRoot))
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (request, cancellationToken) =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _timeProvider);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                var feedbacks = new List<string>();
                var reasons = new List<string>();
                var remaining = 6_144;
                var resolvedWorkspaceRoot = workspaceRoot
                                            ?? _sessionWorkspaceRootResolver?.Invoke(request.SessionId);
                foreach (var hook in hooks)
                {
                    if (request.RunKind != AgentRunKind.Root &&
                        !hook.Descriptor.InspectionsTurnStopSubagents) continue;
                    var descriptor = hook.Descriptor;
                    var id = hook.Registration.PluginId;
                    var payload = new TurnStopInvokePayload(
                        request.SessionId.Value.ToString("D"),
                        request.RunId.Value.ToString("D"),
                        request.RunKind == AgentRunKind.Root ? "root" : "subagent",
                        request.ContinuationAttempt,
                        request.MaxContinuations,
                        descriptor.ContentAccess.CanReadAssistantOutput
                            ? request.AssistantText is { } assistant
                                ? BoundHookText(assistant, 16_384)
                                : null
                            : null,
                        request.ToolsInvoked.ToArray(),
                        resolvedWorkspaceRoot,
                        ResolveOptions(id));
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var serialized = JsonSerializer.SerializeToElement(
                            payload, AgentHookJsonContext.Default.TurnStopInvokePayload);
                        var outcome = await _invocations.InvokeExportAsync(hook, serialized, budget.Token)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (outcome is not { } result) continue;
                        if (result.IsError)
                        {
                            _logger.LogWarning(
                                "Agent hook {Point} failed for plugin {PluginId}.",
                                ReplExtensionPointName.TurnStop, id);
                            continue;
                        }

                        if (!TryReadTurnStopDecision(result.Value, out var feedback, out var reason)) continue;
                        if (!string.IsNullOrWhiteSpace(reason))
                        {
                            var boundedReason = BoundHookText(SanitizeHookReason(reason), 256);
                            if (boundedReason.Length > 0) reasons.Add(boundedReason);
                        }
                        if (feedback is not null && remaining > 0)
                        {
                            var separator = feedbacks.Count == 0 ? 0 : 2;
                            var allowance = Math.Min(2_048, remaining - separator);
                            if (allowance <= 0) continue;
                            var bounded = BoundHookText(feedback, allowance);
                            if (bounded.Length > 0)
                            {
                                feedbacks.Add(bounded);
                                remaining -= bounded.Length + separator;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        if (!_invocations.IsCurrent(hook)) continue;
                        _logger.LogWarning(
                            "Agent hook {Point} unavailable for plugin {PluginId}.",
                            ReplExtensionPointName.TurnStop, id);
                        if (timeout.IsCancellationRequested) break;
                    }
                }

                return feedbacks.Count == 0
                    ? AgentTurnStopDecision.Accept
                    : AgentTurnStopDecision.Continue(
                        string.Join("\n\n", feedbacks),
                        reasons.Count == 0 ? null : BoundHookText(string.Join("\n", reasons), 1_024));
            };
        }
    }

    internal AgentToolPostInvokeTransformHook? CaptureToolPostInvokeTransformHook() =>
        ForWorkspace(null).CaptureToolPostInvokeTransformHook();

    private AgentToolPostInvokeTransformHook? CaptureToolPostInvokeTransformHookCore(string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return null;
            var hooks = _contributions.ExportsFor(ReplExtensionPointName.AgentToolPostInvoke)
                .Where(hook => hook.Descriptor.ContentAccess.CanTransformToolResult &&
                               IsPluginVisibleToWorkspaceLock(hook.Registration.PluginId, workspaceRoot))
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (request, cancellationToken) =>
            {
                var original = request.Envelope.Clone();
                var envelope = original;
                var replaced = false;
                string? lastNote = null;
                foreach (var hook in hooks)
                {
                    var descriptor = hook.Descriptor;
                    var id = hook.Registration.PluginId;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3), _timeProvider);
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, timeout.Token);
                    var status = request.Status;
                    if (envelope.ValueKind == JsonValueKind.Object &&
                        envelope.TryGetProperty("status", out var statusElement) &&
                        statusElement.ValueKind == JsonValueKind.String)
                        status = statusElement.GetString() switch
                        {
                            "ok" => "succeeded",
                            "cancelled" => "cancelled",
                            _ => "failed"
                        };
                    var payload = new ToolPostInvokeTransformPayload(
                        "tool.after",
                        request.SessionId.Value.ToString("D"),
                        request.RunId.Value.ToString("D"),
                        request.CallId.Value.ToString("D"),
                        request.Tool,
                        request.Arguments.Clone(),
                        status,
                        envelope.Clone(),
                        ResolveOptions(id));
                    bool failed;
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var serialized = JsonSerializer.SerializeToElement(
                            payload, AgentHookJsonContext.Default.ToolPostInvokeTransformPayload);
                        var outcome = await _invocations.InvokeExportAsync(hook, serialized, budget.Token)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (outcome is not { } result) continue;
                        if (result.IsError ||
                            !TryReadTransformDecision(result.Value, out var replace, out var replacement, out var note))
                        {
                            _logger.LogWarning(
                                "Agent hook {Point} failed for plugin {PluginId}.",
                                ReplExtensionPointName.AgentToolPostInvoke, id);
                            failed = true;
                        }
                        else if (!replace)
                        {
                            continue;
                        }
                        else if (replacement is not { } value)
                        {
                            _logger.LogWarning(
                                "Agent hook {Point} returned an invalid replacement for plugin {PluginId}: {Reason}.",
                                ReplExtensionPointName.AgentToolPostInvoke,
                                id,
                                "missing result");
                            failed = true;
                        }
                        else if (!AgentToolPostInvokeValidation.IsValidReplacement(
                                     envelope, value, out var rejection))
                        {
                            _logger.LogWarning(
                                "Agent hook {Point} returned an invalid replacement for plugin {PluginId}: {Reason}.",
                                ReplExtensionPointName.AgentToolPostInvoke,
                                id,
                                rejection);
                            failed = true;
                        }
                        else
                        {
                            envelope = value.Clone();
                            replaced = true;
                            lastNote = note is null ? null : BoundHookText(note, 256);
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        if (!_invocations.IsCurrent(hook)) continue;
                        _logger.LogWarning(
                            "Agent hook {Point} unavailable for plugin {PluginId}.",
                            ReplExtensionPointName.AgentToolPostInvoke, id);
                        failed = true;
                    }

                    if (failed && descriptor.ToolResultTransformFailurePolicy == "failClosed")
                    {
                        var stub = AgentToolPostInvokeValidation.WithheldEnvelope(original);
                        return AgentToolPostInvokeTransformDecision.Replace(stub);
                    }
                }

                return replaced
                    ? AgentToolPostInvokeTransformDecision.Replace(envelope, lastNote)
                    : AgentToolPostInvokeTransformDecision.Keep;
            };
        }
    }

    private static bool TryReadTurnStopDecision(
        JsonElement? value,
        out string? feedback,
        out string? reason)
    {
        feedback = null;
        reason = null;
        if (value is not { ValueKind: JsonValueKind.Object } reply) return false;
        if (!reply.TryGetProperty("decision", out var decision) ||
            decision.ValueKind != JsonValueKind.String) return false;
        switch (decision.GetString())
        {
            case "accept":
                return true;
            case "continue":
                if (!reply.TryGetProperty("feedback", out var text) ||
                    text.ValueKind != JsonValueKind.String) return false;
                feedback = text.GetString();
                if (reply.TryGetProperty("reason", out var reasonValue) &&
                    reasonValue.ValueKind == JsonValueKind.String)
                    reason = reasonValue.GetString();
                return true;
            default:
                return false;
        }
    }

    private static string SanitizeHookReason(string reason)
    {
        var builder = new StringBuilder(reason.Length);
        foreach (var character in reason)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character);
            builder.Append(char.IsControl(character) ||
                          category is System.Globalization.UnicodeCategory.Format
                              or System.Globalization.UnicodeCategory.LineSeparator
                              or System.Globalization.UnicodeCategory.ParagraphSeparator
                ? ' '
                : character);
        }

        return builder.ToString().Trim();
    }

    private static bool TryReadTransformDecision(
        JsonElement? value,
        out bool replace,
        out JsonElement? replacement,
        out string? note)
    {
        replace = false;
        replacement = null;
        note = null;
        if (value is not { } result) return true;
        if (result.ValueKind == JsonValueKind.Null) return true;
        if (result.ValueKind != JsonValueKind.Object) return false;
        if (!result.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
            return false;
        switch (action.GetString())
        {
            case "keep":
                return true;
            case "replace":
                if (!result.TryGetProperty("result", out var replacementValue)) return false;
                replace = true;
                replacement = replacementValue.Clone();
                if (result.TryGetProperty("note", out var noteValue) && noteValue.ValueKind == JsonValueKind.String)
                    note = noteValue.GetString();
                return true;
            default:
                return false;
        }
    }

    private static string BoundHookText(string text, int maximumCharacters)
    {
        if (maximumCharacters <= 0 || string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (text.Length <= maximumCharacters) return text;
        var length = maximumCharacters - 1;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    internal AgentToolPreInvokeHook? CaptureToolPreInvokeHook() =>
        ForWorkspace(null).CaptureToolPreInvokeHook();

    private AgentToolPreInvokeHook? CaptureToolPreInvokeHookCore(string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return null;
            var hooks = _contributions.ExportsFor(ReplExtensionPointName.AgentToolPreInvoke)
                .Where(hook => IsPluginVisibleToWorkspaceLock(hook.Registration.PluginId, workspaceRoot))
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (notification, cancellationToken) =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                var requireApproval = false;
                string? approvalReason = null;
                foreach (var hook in hooks)
                {
                    var registration = hook.Registration;
                    var id = registration.PluginId;
                    var payload = hook.Descriptor.ContentAccess.CanReadToolContent
                        ? notification : notification with { Arguments = null, Result = null };
                    payload = payload with { Options = ResolveOptions(id) };
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var request = JsonSerializer.SerializeToElement(
                            payload, AgentHookJsonContext.Default.AgentLifecycleEvent);
                        var response = await _invocations.InvokeExportAsync(hook, request, budget.Token).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (response is not { } outcome) continue;
                        if (outcome.IsError)
                        {
                            _logger.LogWarning(
                                "Agent hook {Point} failed for plugin {PluginId}.",
                                ReplExtensionPointName.AgentToolPreInvoke, id);
                            return AgentToolPreInvokeDecision.Deny(
                                "A tool policy plugin failed; the call was denied.");
                        }

                        var (action, reason) = ReadPreInvokeDecision(outcome.Value);
                        if (action == AgentToolPreInvokeAction.Deny)
                            return AgentToolPreInvokeDecision.Deny(reason);
                        if (action == AgentToolPreInvokeAction.RequireApproval)
                        {
                            requireApproval = true;
                            approvalReason ??= reason;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        if (!_invocations.IsCurrent(hook)) continue;
                        _logger.LogWarning(
                            "Agent hook {Point} unavailable for plugin {PluginId}.",
                            ReplExtensionPointName.AgentToolPreInvoke, id);
                        return AgentToolPreInvokeDecision.Deny(
                            timeout.IsCancellationRequested
                                ? "A tool policy hook timed out; the call was denied."
                                : "A tool policy hook failed; the call was denied.");
                    }
                }

                return requireApproval
                    ? AgentToolPreInvokeDecision.RequireApproval(approvalReason)
                    : AgentToolPreInvokeDecision.Allow;
            };
        }
    }

    private static (AgentToolPreInvokeAction Action, string? Reason) ReadPreInvokeDecision(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } reply)
            return (AgentToolPreInvokeAction.Deny, "The tool policy plugin returned a malformed decision.");

        string? reason = null;
        if (reply.TryGetProperty("reason", out var reasonValue) &&
            reasonValue.ValueKind == JsonValueKind.String)
            reason = BoundPolicyReason(reasonValue.GetString());

        if (reply.TryGetProperty("decision", out var decisionValue))
        {
            if (decisionValue.ValueKind != JsonValueKind.String)
                return (AgentToolPreInvokeAction.Deny, "The tool policy plugin returned a malformed decision.");
            return decisionValue.GetString() switch
            {
                "allow" => (AgentToolPreInvokeAction.Allow, reason),
                "deny" => (AgentToolPreInvokeAction.Deny, reason),
                "requireApproval" => (AgentToolPreInvokeAction.RequireApproval, reason),
                _ => (AgentToolPreInvokeAction.Deny, "The tool policy plugin returned an unknown decision.")
            };
        }

        if (reply.TryGetProperty("allow", out var allowValue) &&
            allowValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return (allowValue.GetBoolean() ? AgentToolPreInvokeAction.Allow : AgentToolPreInvokeAction.Deny, reason);

        return (AgentToolPreInvokeAction.Deny, "The tool policy plugin returned a malformed decision.");
    }

    private static string? BoundPolicyReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var trimmed = reason.Trim();
        const int maximum = 256;
        if (trimmed.Length <= maximum) return trimmed;
        var length = maximum - 1;
        if (char.IsHighSurrogate(trimmed[length - 1])) length--;
        return trimmed[..length] + "…";
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentLifecycleEvent))]
[JsonSerializable(typeof(TurnStopInvokePayload))]
[JsonSerializable(typeof(ToolPostInvokeTransformPayload))]
internal sealed partial class AgentHookJsonContext : JsonSerializerContext;

internal sealed record TurnStopInvokePayload(
    string SessionId,
    string RunId,
    string RunKind,
    int ContinuationAttempt,
    int MaxContinuations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssistantText,
    string[] ToolsInvoked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? WorkspaceRoot,
    JsonElement Options);

internal sealed record ToolPostInvokeTransformPayload(
    string Event,
    string SessionId,
    string RunId,
    string CallId,
    string Tool,
    JsonElement Arguments,
    string Status,
    JsonElement Result,
    JsonElement Options);
