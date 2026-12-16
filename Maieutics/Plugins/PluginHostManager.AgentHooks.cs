using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    internal AgentLifecycleHook? CaptureAgentHooks()
    {
        lock (_gate)
        {
            if (!_contributionsEnabled || _contributions is null) return null;
            var hooks = _contributions.ActiveExports
                .Where(entry => entry.Registration.ExtensionPoint is ReplExtensionPointName.AgentToolPostInvoke
                    or ReplExtensionPointName.SessionLifecycle)
                .OrderBy(entry => entry.Registration.PluginId, StringComparer.Ordinal)
                .ThenBy(entry => entry.Registration.ExportName, StringComparer.Ordinal)
                .ToArray();
            if (hooks.Length == 0) return null;

            return async (notification, cancellationToken) =>
            {
                var point = notification.Event switch
                {
                    "tool.after" => ReplExtensionPointName.AgentToolPostInvoke,
                    "created" or "resumed" or "forked" or "turn.beforeSubmit" or "turn.completed"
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
                    var id = registration.PluginId;
                    bool Current()
                    {
                        lock (_gate)
                            return _contributionsEnabled && !_lifetime.IsCancellationRequested &&
                                IsPluginActiveLock(id) && _contributions.IsCurrent(hook);
                    }

                    if (!Current()) continue;

                    var payload = hook.Descriptor.InspectionsContentReadAll
                        ? notification : notification with { Arguments = null, Result = null };
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var request = JsonSerializer.SerializeToElement(payload, AgentHookJsonContext.Default.AgentLifecycleEvent);
                        var outcome = await InvokeExtensionPointAsync(id, registration.ExportName, point, request, budget.Token)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!Current()) continue;
                        if (outcome.IsError)
                            _logger.LogWarning("Agent hook {Point} failed for plugin {PluginId}.", point, id);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        if (!Current()) continue;
                        _logger.LogWarning("Agent hook {Point} unavailable for plugin {PluginId}.", point, id);
                        if (timeout.IsCancellationRequested) return false;
                    }
                }

                return true;
            };
        }
    }

    internal AgentToolPreInvokeHook? CaptureToolPreInvokeHook()
    {
        lock (_gate)
        {
            if (!_contributionsEnabled || _contributions is null) return null;
            var hooks = _contributions.ActiveExports
                .Where(entry => entry.Registration.ExtensionPoint == ReplExtensionPointName.AgentToolPreInvoke)
                .OrderBy(entry => entry.Registration.PluginId, StringComparer.Ordinal)
                .ThenBy(entry => entry.Registration.ExportName, StringComparer.Ordinal)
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
                    bool Current()
                    {
                        lock (_gate)
                            return _contributionsEnabled && !_lifetime.IsCancellationRequested &&
                                IsPluginActiveLock(id) && _contributions.IsCurrent(hook);
                    }

                    if (!Current()) continue;
                    var payload = hook.Descriptor.InspectionsContentReadAll
                        ? notification : notification with { Arguments = null, Result = null };
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var request = JsonSerializer.SerializeToElement(
                            payload, AgentHookJsonContext.Default.AgentLifecycleEvent);
                        var outcome = await InvokeExtensionPointAsync(
                            id, registration.ExportName, ReplExtensionPointName.AgentToolPreInvoke,
                            request, budget.Token).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!Current()) continue;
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
                        if (!Current()) continue;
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
internal sealed partial class AgentHookJsonContext : JsonSerializerContext;
