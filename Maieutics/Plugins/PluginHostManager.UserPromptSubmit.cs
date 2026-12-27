using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed record UserPromptSubmitEvaluateRequest(
    string SubmissionId,
    string SessionId,
    string Text,
    string? TemplateName,
    int AttachmentCount,
    string? WorkspaceRoot);

internal sealed record UserPromptSubmitEvaluation(
    bool Allowed,
    string? Reason = null,
    IReadOnlyList<string>? AdditionalContext = null);

internal sealed partial class PluginHostManager
{
    internal async Task<UserPromptSubmitEvaluation> EvaluateUserPromptSubmitAsync(
        UserPromptSubmitEvaluateRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Contributions.ContributionCoordinator.Export[] hooks;
        List<ExternalHookBinding> externalHooks;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(request.WorkspaceRoot)) return new UserPromptSubmitEvaluation(true);
            hooks = _contributions.ExportsFor(ReplExtensionPointName.UserPromptSubmit)
                .Where(hook => IsPluginVisibleToWorkspaceLock(hook.Registration.PluginId, request.WorkspaceRoot))
                .ToArray();
            externalHooks = CaptureExternalHooksLock(request.WorkspaceRoot, "UserPromptSubmit");
        }

        if (hooks.Length == 0 && externalHooks.Count == 0) return new UserPromptSubmitEvaluation(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var additional = new List<string>();
        foreach (var hook in hooks)
        {
            var descriptor = hook.Descriptor;
            var id = hook.Registration.PluginId;
            var payload = new UserPromptSubmitInvokePayload(
                request.SubmissionId,
                FormatSessionId(request.SessionId),
                descriptor.ContentAccess.CanReadUserInput
                    ? request.Text
                    : null,
                request.TemplateName,
                request.AttachmentCount,
                request.WorkspaceRoot,
                ResolveOptions(id));
            try
            {
                budget.Token.ThrowIfCancellationRequested();
                var serialized = JsonSerializer.SerializeToElement(
                    payload, UserPromptSubmitJsonContext.Default.UserPromptSubmitInvokePayload);
                var outcome = await _invocations.InvokeExportAsync(hook, serialized, budget.Token)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (outcome is not { } result) continue;
                if (result.IsError)
                {
                    _logger.LogWarning(
                        "Agent hook {Point} failed for plugin {PluginId}.",
                        ReplExtensionPointName.UserPromptSubmit, id);
                    return new UserPromptSubmitEvaluation(
                        false, "A user submission policy plugin failed; the submission was denied.");
                }

                var decision = ReadUserPromptSubmitDecision(result.Value);
                if (!decision.Allow)
                    return new UserPromptSubmitEvaluation(false, decision.Reason);
                if (!string.IsNullOrWhiteSpace(decision.AdditionalContext))
                    additional.Add(decision.AdditionalContext);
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
                    ReplExtensionPointName.UserPromptSubmit, id);
                return new UserPromptSubmitEvaluation(
                    false,
                    timeout.IsCancellationRequested
                        ? "A user submission policy hook timed out; the submission was denied."
                        : "A user submission policy hook failed; the submission was denied.");
            }
        }

        AgentSessionId? submitSession = null;
        if (AgentSessionId.TryParse(request.SessionId, out var parsedSession))
            submitSession = parsedSession;
        foreach (var binding in externalHooks)
        {
            if (!IsExternalHookCurrent(binding, request.WorkspaceRoot)) continue;
            var resolvedRoot = request.WorkspaceRoot ?? binding.WorkspaceRoot ??
                               _overlayWorkspaceRoot ?? binding.Descriptor.WorkspaceRoot ??
                               Directory.GetCurrentDirectory();
            var payload = BuildUserPromptPayload(binding, request);
            try
            {
                var run = await RunExternalHookAsync(
                    binding, payload, resolvedRoot, submitSession, budget.Token).ConfigureAwait(false);
                if (!IsExternalHookCurrent(binding, request.WorkspaceRoot)) continue;
                var decision = ReadExternalDecision(run);
                if (decision.Kind != ExternalHookDecisionKind.Allow)
                {
                    var reason = decision.Kind == ExternalHookDecisionKind.Deny
                        ? decision.Reason
                        : "The external submission policy hook requires approval.";
                    return new UserPromptSubmitEvaluation(
                        false,
                        string.IsNullOrWhiteSpace(reason)
                            ? "The submission was denied by an external hook."
                            : reason);
                }

                if (!string.IsNullOrWhiteSpace(decision.AdditionalContext))
                    additional.Add(decision.AdditionalContext);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(
                    "External hook '{Hook}' unavailable for plugin '{PluginId}'.",
                    binding.Declaration.Name, binding.Descriptor.Id);
                return new UserPromptSubmitEvaluation(
                    false, "An external submission policy hook failed; the submission was denied.");
            }
        }

        return new UserPromptSubmitEvaluation(true, AdditionalContext: additional.Count == 0 ? null : additional);
    }

    private static (bool Allow, string? Reason, string? AdditionalContext) ReadUserPromptSubmitDecision(
        JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } reply)
            return (false, "A user submission policy hook returned a malformed decision.", null);
        if (!reply.TryGetProperty("decision", out var decision) ||
            decision.ValueKind != JsonValueKind.String)
            return (false, "A user submission policy hook returned a malformed decision.", null);
        switch (decision.GetString())
        {
            case "allow":
                string? additional = null;
                if (reply.TryGetProperty("additionalUserContext", out var context) &&
                    context.ValueKind != JsonValueKind.Null)
                {
                    if (context.ValueKind != JsonValueKind.String)
                        return (false, "A user submission policy hook returned malformed additional context.", null);
                    additional = context.GetString();
                }

                return (true, null, additional);
            case "deny":
                string? reason = null;
                if (reply.TryGetProperty("reason", out var reasonElement) &&
                    reasonElement.ValueKind == JsonValueKind.String)
                    reason = BoundHookText(SanitizeReason(reasonElement.GetString() ?? string.Empty), 256);
                return (false,
                    string.IsNullOrWhiteSpace(reason)
                        ? "The submission was denied by a policy hook."
                        : reason,
                    null);
            default:
                return (false, "A user submission policy hook returned an unknown decision.", null);
        }
    }

    private static string SanitizeReason(string reason)
    {
        var builder = new System.Text.StringBuilder(reason.Length);
        foreach (var character in reason)
            builder.Append(char.IsControl(character) ? ' ' : character);
        return builder.ToString().Trim();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UserPromptSubmitInvokePayload))]
internal sealed partial class UserPromptSubmitJsonContext : JsonSerializerContext;

internal sealed record UserPromptSubmitInvokePayload(
    string SubmissionId,
    string SessionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TemplateName,
    int AttachmentCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? WorkspaceRoot,
    JsonElement Options);
