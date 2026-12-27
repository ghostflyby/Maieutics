using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins.Contributions;
using Maieutics.Processes;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    private const int ExternalHookMaximumOutputBytes = 32 * 1024;
    private const int ExternalHookMaximumPayloadBytes = 64 * 1024;
    private const int ExternalHookMaximumContentCharacters = 16 * 1024;

    private sealed record ExternalHookBinding(
        PluginDescriptor Descriptor,
        ExternalHookDeclaration Declaration,
        string? WorkspaceRoot,
        Regex? Matcher);

    private sealed record ExternalHookRunResult(
        bool Failed,
        string? FailureCode,
        string? Error,
        int? ExitCode,
        bool TimedOut,
        string Stdout,
        string Stderr,
        JsonElement? Reply,
        bool ReplyInvalid = false);

    internal enum ExternalHookDecisionKind
    {
        Allow,
        Deny,
        RequireApproval,
        Continue
    }

    private sealed record ExternalHookDecision(
        ExternalHookDecisionKind Kind,
        string? Reason = null,
        string? AdditionalContext = null);

    private List<ExternalHookBinding> CaptureExternalHooksLock(string? workspaceRoot, string foreignEvent)
    {
        if (!IsContributionsEnabledLock(workspaceRoot)) return [];
        var result = new List<ExternalHookBinding>();
        foreach (var descriptor in PublishedDescriptorsLock()
                     .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot))
                     .OrderBy(static descriptor => descriptor.Id, StringComparer.Ordinal))
            CollectExternalHookBindings(descriptor, workspaceRoot, foreignEvent, result);

        var hooksRoot = workspaceRoot ?? _overlayWorkspaceRoot;
        if (!string.IsNullOrWhiteSpace(hooksRoot) &&
            WorkspaceHooksDescriptor(hooksRoot) is { } workspaceHooks &&
            IsWorkspaceHooksApproved(workspaceHooks, hooksRoot))
            CollectExternalHookBindings(workspaceHooks, hooksRoot, foreignEvent, result);
        return result;
    }

    private bool IsExternalHookCurrent(ExternalHookBinding binding, string? workspaceRoot)
    {
        var hooksRoot = workspaceRoot ?? binding.WorkspaceRoot ?? _overlayWorkspaceRoot;
        if (binding.Descriptor.CompatibilityFormat == "claude-workspace-hooks")
        {
            if (string.IsNullOrWhiteSpace(hooksRoot)) return false;
            var current = WorkspaceHooksDescriptor(hooksRoot);
            return current is not null &&
                   IsWorkspaceHooksApproved(current, hooksRoot) &&
                   string.Equals(
                       PluginDeclarationFingerprint.Compute(current),
                       PluginDeclarationFingerprint.Compute(binding.Descriptor),
                       StringComparison.Ordinal);
        }

        lock (_gate)
        {
            if (!IsContributionsEnabledLock(hooksRoot)) return false;
            var current = TryGetDescriptorLock(binding.Descriptor.Id);
            if (current is null ||
                !IsPluginVisibleToWorkspaceLock(current.Id, hooksRoot) ||
                !IsPluginActiveLock(current.Id) ||
                _approvals.StateLock(current.Id) is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn))
                return false;
            return string.Equals(
                PluginDeclarationFingerprint.Compute(current),
                PluginDeclarationFingerprint.Compute(binding.Descriptor),
                StringComparison.Ordinal);
        }
    }

    private void CollectExternalHookBindings(
        PluginDescriptor descriptor,
        string? workspaceRoot,
        string foreignEvent,
        List<ExternalHookBinding> result)
    {
        foreach (var entry in descriptor.Extensions.Where(static entry =>
                     entry.Kind == ExternalHookCommandContributionKind.ExtensionKind))
        {
            ExternalHookDeclaration declaration;
            try
            {
                declaration = ExternalHookCommandContributionKind.Parse(entry.Data);
            }
            catch (JsonException exception)
            {
                _logger.LogWarning(
                    "External hook declaration on plugin '{PluginId}' is invalid: {Reason}",
                    descriptor.Id, exception.Message);
                continue;
            }

            if (!string.Equals(declaration.Event, foreignEvent, StringComparison.Ordinal)) continue;
            Regex? matcher = null;
            if (declaration.Matcher is { Length: > 0 } pattern)
            {
                var diagnostics = new List<string>();
                if (!ToolAliasCatalog.TryCompileMatcher(pattern, "hook", diagnostics, out matcher))
                {
                    foreach (var diagnostic in diagnostics)
                        _logger.LogWarning(
                            "External hook declaration on plugin '{PluginId}' is invalid: {Diagnostic}",
                            descriptor.Id, diagnostic);
                    continue;
                }
            }

            result.Add(new ExternalHookBinding(descriptor, declaration, workspaceRoot, matcher));
        }
    }

    internal CompatibilityPluginLockFile ReadInstalledPluginLock()
    {
        if (string.IsNullOrWhiteSpace(_lockFilePath) || !File.Exists(_lockFilePath))
            return new CompatibilityPluginLockFile(
                1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));
        try
        {
            return CompatibilityJson.Deserialize(
                       File.ReadAllText(_lockFilePath),
                       CompatibilityJsonContext.Default.CompatibilityPluginLockFile)
                   is { Version: 1, Plugins: not null } file
                ? new CompatibilityPluginLockFile(
                    1,
                    new Dictionary<string, CompatibilityLockedPlugin>(file.Plugins, StringComparer.Ordinal))
                : new CompatibilityPluginLockFile(
                    1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CompatibilityPluginLockFile(
                1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));
        }
    }

    private PluginDescriptor? WorkspaceHooksDescriptor(string workspaceRoot)
    {
        var options = _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions();
        if (!options.ClaudeWorkspace.ExternalHooks) return null;
        return WorkspaceCompatibilityAssets.Load(workspaceRoot, options).Descriptors
            .FirstOrDefault(static descriptor =>
                string.Equals(descriptor.Id, WorkspaceCompatibilityAssets.ClaudeWorkspaceHooksPluginId, StringComparison.Ordinal));
    }

    private bool IsWorkspaceHooksApproved(PluginDescriptor descriptor, string workspaceRoot)
    {
        var record = _approvals.FindIdentity(WorkspaceCompatibilityAssets.WorkspaceHooksApprovalIdentity(workspaceRoot));
        return record is not null &&
               string.Equals(record.Fingerprint, PluginDeclarationFingerprint.Compute(descriptor), StringComparison.Ordinal);
    }

    private PluginApprovalInfo? WorkspaceHooksApprovalInfo(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || WorkspaceHooksDescriptor(workspaceRoot) is not { } descriptor)
            return null;
        var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
        var record = _approvals.FindIdentity(WorkspaceCompatibilityAssets.WorkspaceHooksApprovalIdentity(workspaceRoot));
        var state = record is not null && string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal)
            ? PluginApprovalState.Approved
            : PluginApprovalState.PendingApproval;
        return new PluginApprovalInfo(
            descriptor.Id,
            descriptor.Name,
            state,
            fingerprint,
            record?.Fingerprint,
            descriptor.Permissions,
            record?.Grants,
            descriptor.Workers.Count,
            descriptor.IsBuiltIn,
            PluginScope.Workspace,
            workspaceRoot);
    }

    private PluginDeclarationReview? WorkspaceHooksReview(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || WorkspaceHooksDescriptor(workspaceRoot) is not { } descriptor)
            return null;
        var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
        var record = _approvals.FindIdentity(WorkspaceCompatibilityAssets.WorkspaceHooksApprovalIdentity(workspaceRoot));
        var proposed = PluginDeclarationFingerprint.Describe(descriptor);
        var approved = record is null ? null
            : string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal) ? proposed
            : record.Declaration ?? PluginDeclarationFingerprint.DescribeGrants(record.Grants);
        var state = record is not null && string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal)
            ? PluginApprovalState.Approved
            : PluginApprovalState.PendingApproval;
        return new PluginDeclarationReview(
            descriptor.Id, descriptor.Name, state, fingerprint, record?.Fingerprint, proposed, approved);
    }

    private string ApproveWorkspaceHooks(string workspaceRoot, string? reviewedFingerprint)
    {
        if (WorkspaceHooksDescriptor(workspaceRoot) is not { } descriptor)
            throw new InvalidOperationException("No workspace Claude hooks are discovered for this workspace.");
        var fingerprint = PluginDeclarationFingerprint.Compute(descriptor);
        if (reviewedFingerprint is not null &&
            !string.Equals(reviewedFingerprint, fingerprint, StringComparison.Ordinal))
            throw new PluginDeclarationChangedException();
        _approvals.SetIdentity(
            WorkspaceCompatibilityAssets.WorkspaceHooksApprovalIdentity(workspaceRoot),
            new PluginApprovalRecord(
                fingerprint,
                descriptor.Name,
                _timeProvider.GetUtcNow(),
                descriptor.Permissions,
                PluginDeclarationFingerprint.Describe(descriptor)));
        return $"Approved '{descriptor.Name}' — external workspace hooks are active.";
    }

    private string RevokeWorkspaceHooks(string workspaceRoot)
    {
        var removed = _approvals.RemoveIdentity(
            WorkspaceCompatibilityAssets.WorkspaceHooksApprovalIdentity(workspaceRoot));
        return removed
            ? "Revoked 'Claude workspace hooks' — external workspace hooks are inactive until re-approved."
            : "Workspace Claude hooks have no approval to revoke.";
    }

    private string ResolveExternalHookWorkspaceRoot(
        ExternalHookBinding binding,
        AgentSessionId? sessionId,
        string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot)) return explicitRoot;
        if (!string.IsNullOrWhiteSpace(binding.WorkspaceRoot)) return binding.WorkspaceRoot;
        if (!string.IsNullOrWhiteSpace(_overlayWorkspaceRoot)) return _overlayWorkspaceRoot;
        if (sessionId is { } addressed &&
            _sessionWorkspaceRootResolver?.Invoke(addressed) is { Length: > 0 } resolved)
            return resolved;
        if (!string.IsNullOrWhiteSpace(binding.Descriptor.WorkspaceRoot)) return binding.Descriptor.WorkspaceRoot;
        return Directory.GetCurrentDirectory();
    }

    private static bool TryResolveSessionId(Guid? value, out AgentSessionId sessionId)
    {
        if (value is { } guid && guid != Guid.Empty)
        {
            sessionId = new AgentSessionId(guid);
            return true;
        }

        sessionId = default;
        return false;
    }

    private async Task<ExternalHookRunResult> RunExternalHookAsync(
        ExternalHookBinding binding,
        JsonElement payload,
        string workspaceRoot,
        AgentSessionId? sessionId,
        CancellationToken cancellationToken)
    {
        if (binding.Declaration.Type == "prompt")
            return await RunExternalPromptHookAsync(binding, payload, workspaceRoot, cancellationToken)
                .ConfigureAwait(false);
        return await RunExternalCommandHookAsync(binding, payload, workspaceRoot, sessionId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ExternalHookRunResult> RunExternalPromptHookAsync(
        ExternalHookBinding binding,
        JsonElement payload,
        string workspaceRoot,
        CancellationToken cancellationToken)
    {
        var model = _modelCapabilities ??
                    _services?.GetService(typeof(PluginModelCapabilities)) as PluginModelCapabilities;
        if (model is null)
            return FailedExternalHook("model_unavailable", "The kernel model capability is not available.");
        if (!binding.Descriptor.Capabilities.Contains(ReplCapabilityName.ModelComplete, StringComparer.Ordinal))
            return FailedExternalHook("capability_not_approved",
                "The plugin does not carry the model.complete capability required by its prompt hook.");

        var payloadText = payload.GetRawText();
        var input = binding.Declaration.Prompt + "\n\nEvent JSON:\n" + payloadText;
        if (input.Length > 30_000) input = input[..30_000];
        const string systemPrompt =
            "You are a hook evaluator. Read the event JSON and reply with exactly one JSON object " +
            "{\"decision\":\"allow\"|\"deny\"|\"block\"|\"ask\",\"reason\":\"...\"}. " +
            "Return allow when the action may proceed, deny or block when it must stop, and ask when a human decision is required.";
        try
        {
            var request = new PluginModelCompleteRequest(
                Profile: null,
                SystemPrompt: systemPrompt,
                Input: input,
                MaxOutputTokens: 512);
            var requestElement = JsonSerializer.SerializeToElement(
                request, PluginModelCapabilityJsonContext.Default.PluginModelCompleteRequest);
            var result = await model.ExecuteAsync(binding.Descriptor.Id, requestElement, cancellationToken)
                .ConfigureAwait(false);
            var text = result.TryGetProperty("text", out var textElement) &&
                       textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString() ?? string.Empty
                : string.Empty;
            if (!TryParseJsonReply(text, out var reply, out var parseError))
                return new ExternalHookRunResult(
                    true, "prompt_hook_invalid_output", parseError, 0, false, text, string.Empty, null, true);
            return new ExternalHookRunResult(false, null, null, 0, false, text, string.Empty, reply);
        }
        catch (PluginCapabilityException exception)
        {
            return FailedExternalHook(exception.Code, exception.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(
                "Prompt hook '{Hook}' failed for plugin '{PluginId}' ({ErrorType}).",
                binding.Declaration.Name, binding.Descriptor.Id, exception.GetType().Name);
            return FailedExternalHook("prompt_hook_failed", "The prompt hook evaluation failed.");
        }
    }

    private async Task<ExternalHookRunResult> RunExternalCommandHookAsync(
        ExternalHookBinding binding,
        JsonElement payload,
        string workspaceRoot,
        AgentSessionId? sessionId,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return FailedExternalHook("sandbox_unavailable",
                "External hook commands require a native process sandbox launcher; Windows has none.");
        var sandbox = _processSandboxPolicy ??
                      _services?.GetService(typeof(IProcessSandboxPolicy)) as IProcessSandboxPolicy;
        if (sandbox is null)
            return FailedExternalHook("sandbox_unavailable",
                "No process sandbox policy is configured; external hook commands cannot run.");
        var shell = File.Exists("/bin/sh") ? "/bin/sh" : "/usr/bin/sh";
        if (!File.Exists(shell))
            return FailedExternalHook("sandbox_unavailable", "No POSIX shell is available for external hook commands.");
        var arguments = new List<string> { "-c", binding.Declaration.Command ?? string.Empty };
        var policy = AcquireExternalHookPolicy(workspaceRoot, sessionId);
        if (policy is null)
            return FailedExternalHook(
                "permission_unavailable",
                "The session permission policy is unavailable; external hook commands cannot run.");
        var plan = sandbox.Plan(
            policy,
            shell,
            arguments,
            outsideSandbox: false,
            workingDirectory: workspaceRoot,
            hasTerminal: false,
            sessionId: sessionId);
        if (plan is not ProcessLaunchPlan.LaunchPlan launch || !launch.Sandboxed)
        {
            var reason = plan switch
            {
                ProcessLaunchPlan.DeniedPlan denied => denied.Reason,
                ProcessLaunchPlan.ApprovalRequiredPlan required => required.Reason,
                ProcessLaunchPlan.LaunchPlan unsandboxed => unsandboxed.Sandboxed
                    ? "The hook launch plan was not sandboxed."
                    : "External hook commands require plan.Sandboxed == true.",
                _ => "The hook launch plan was refused."
            };
            return FailedExternalHook("sandbox_unavailable", reason);
        }

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        void Allow(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) environment[name] = value;
        }

        Allow("PATH", Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin:/usr/sbin:/sbin");
        Allow("MAIEUTICS_WORKSPACE_ROOT", workspaceRoot);
        Allow("MAIEUTICS_HOOK_EVENT", binding.Declaration.Event);
        Allow("MAIEUTICS_PLUGIN_ID", binding.Descriptor.Id);
        var sanitizedLaunch = launch with { Environment = environment };
        var stdin = Encoding.UTF8.GetBytes(payload.GetRawText());
        try
        {
            if (stdin.Length > ExternalHookMaximumPayloadBytes)
                return FailedExternalHook("hook_payload_too_large", "The filtered hook payload exceeds 64 KiB.");
            var result = await ProcessSpawnFunctions.RunAsync(
                    sanitizedLaunch,
                    stdin,
                    TimeSpan.FromMilliseconds(Math.Min(
                        binding.Declaration.TimeoutMs,
                        binding.Declaration.Event == "Stop" ? 10_000 : 5_000)),
                    workspaceRoot,
                    cancellationToken,
                    ExternalHookMaximumOutputBytes)
                .ConfigureAwait(false);
            _logger.LogDebug(
                "External hook {Hook} for plugin {PluginId} exited with {ExitCode}.",
                binding.Declaration.Name,
                binding.Descriptor.Id,
                result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "timeout");
            if (result.TimedOut)
                return new ExternalHookRunResult(
                    true, "hook_timeout", "The external hook timed out.", null, true,
                    result.Stdout, result.Stderr, null);
            JsonElement? reply = null;
            var invalid = false;
            if (!string.IsNullOrWhiteSpace(result.Stdout))
            {
                if (TryParseJsonReply(result.Stdout, out var parsed, out _)) reply = parsed;
                else invalid = true;
            }

            return new ExternalHookRunResult(
                false, null, null, result.ExitCode, false, result.Stdout, result.Stderr, reply, invalid);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(
                "External hook '{Hook}' failed to launch for plugin '{PluginId}' ({ErrorType}).",
                binding.Declaration.Name, binding.Descriptor.Id, exception.GetType().Name);
            return FailedExternalHook("hook_failed", "The external hook process could not be started.");
        }
        finally
        {
            launch.ReleaseTemporaryDirectory();
        }
    }

    private EffectivePolicy? AcquireExternalHookPolicy(string workspaceRoot, AgentSessionId? sessionId)
    {
        var acquirer = _permissionAcquirer ??
                       _services?.GetService(typeof(PermissionPolicyAcquirer)) as PermissionPolicyAcquirer;
        if (acquirer is null) return null;
        var workspaces = _workspaceRouter ??
                         _services?.GetService(typeof(SessionWorkspaceRouter)) as SessionWorkspaceRouter;
        Workspace? workspace = sessionId is { } addressed ? workspaces?.TryResolve(addressed) : null;
        if (workspace is null && workspaces is not null)
        {
            try
            {
                workspace = workspaces.Registry.TryGetByPath(workspaceRoot);
            }
            catch (InvalidOperationException)
            {
                // A fixed single-workspace router has no registry; construct the snapshot below.
            }
        }

        workspace ??= Workspace.Create(workspaceRoot, Directory.GetCurrentDirectory());
        var snapshot = workspace.Capture();
        return acquirer.Acquire(
            WorkspacePermissionSurface.ProcessBaseline(snapshot, acquirer.Preset),
            sessionId);
    }

    private static ExternalHookRunResult FailedExternalHook(string code, string error) =>
        new(true, code, LimitText(error, 256), null, false, string.Empty, string.Empty, null);

    private static bool TryParseJsonReply(string text, out JsonElement reply, out string error)
    {
        reply = default;
        error = string.Empty;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var closing = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && closing > firstNewline)
                trimmed = trimmed[(firstNewline + 1)..closing].Trim();
        }

        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            error = "The hook output is not a JSON object.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The hook output is not a JSON object.";
                return false;
            }

            reply = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            error = "The hook output is not valid JSON.";
            return false;
        }
    }

    private static bool IsExternalHookExecutionFailure(ExternalHookRunResult run)
    {
        if (run.Failed) return true;
        if (run.ExitCode == 2) return false;
        return run.ReplyInvalid || run.ExitCode is int exitCode and not (0 or 2);
    }

    private static ExternalHookDecision ReadExternalDecision(ExternalHookRunResult run)
    {
        if (run.Failed)
            return new ExternalHookDecision(
                ExternalHookDecisionKind.Deny,
                run.Error ?? "The external hook failed.");
        if (run.ExitCode == 2)
        {
            var blockReasonText = run.Reply is { } blockReply && TryGetReason(blockReply) is { } blockReason
                ? blockReason
                : FirstNonBlank(run.Stderr, run.Stdout, "Blocked by an external hook.");
            return new ExternalHookDecision(ExternalHookDecisionKind.Deny, blockReasonText);
        }

        if (run.ReplyInvalid)
            return new ExternalHookDecision(
                ExternalHookDecisionKind.Deny, "The external hook returned malformed JSON output.");
        if (run.ExitCode is not (null or 0))
            return new ExternalHookDecision(
                ExternalHookDecisionKind.Deny,
                FirstNonBlank(run.Stderr, "The external hook exited with an error."));
        if (run.Reply is not { } reply)
            return new ExternalHookDecision(ExternalHookDecisionKind.Allow);

        var additional = ReadAdditionalContext(reply);
        if (reply.TryGetProperty("continue", out var continueValue) &&
            continueValue.ValueKind == JsonValueKind.False)
            return new ExternalHookDecision(
                ExternalHookDecisionKind.Deny,
                FirstNonBlank(TryGetPropertyString(reply, "stopReason"),
                    TryGetReason(reply), "Blocked by an external hook."));

        string? decision = null;
        string? reason = TryGetReason(reply);
        if (reply.TryGetProperty("hookSpecificOutput", out var specific) &&
            specific.ValueKind == JsonValueKind.Object)
        {
            decision = TryGetPropertyString(specific, "permissionDecision") ?? decision;
            reason = TryGetPropertyString(specific, "permissionDecisionReason") ?? reason;
            additional ??= TryGetPropertyString(specific, "additionalContext");
        }

        decision ??= TryGetPropertyString(reply, "decision");
        if (decision is null) return new ExternalHookDecision(ExternalHookDecisionKind.Allow, reason, additional);
        return decision.Trim().ToLowerInvariant() switch
        {
            "allow" or "approve" or "accept" =>
                new ExternalHookDecision(ExternalHookDecisionKind.Allow, reason, additional),
            "block" or "deny" =>
                new ExternalHookDecision(ExternalHookDecisionKind.Deny, reason, additional),
            "ask" or "requireapproval" =>
                new ExternalHookDecision(ExternalHookDecisionKind.RequireApproval, reason, additional),
            "continue" =>
                new ExternalHookDecision(ExternalHookDecisionKind.Continue, reason, additional),
            _ => new ExternalHookDecision(
                ExternalHookDecisionKind.Deny, "The external hook returned an unknown decision.")
        };
    }

    private static string? ReadAdditionalContext(JsonElement reply)
    {
        var value = TryGetPropertyString(reply, "additionalContext") ??
                    TryGetPropertyString(reply, "additionalUserContext");
        if (string.IsNullOrWhiteSpace(value)) return null;
        return LimitText(SanitizeInline(value), 4_096);
    }

    private static string? TryGetReason(JsonElement reply)
    {
        var reason = TryGetPropertyString(reply, "reason") ??
                     TryGetPropertyString(reply, "feedback") ??
                     TryGetPropertyString(reply, "stopReason");
        if (string.IsNullOrWhiteSpace(reason)) return null;
        return LimitText(SanitizeInline(reason), 1_024);
    }

    private static string? TryGetPropertyString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value))
                return LimitText(SanitizeInline(value), 512);
        return string.Empty;
    }

    private static string SanitizeInline(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(char.IsControl(character) ? ' ' : character);
        return builder.ToString().Trim();
    }

    private static string LimitText(string text, int maximum)
    {
        if (maximum <= 0 || string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (text.Length <= maximum) return text;
        var length = maximum - 1;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    private static JsonElement BuildExternalEventPayload(
        ExternalHookBinding binding,
        AgentLifecycleEvent notification,
        string foreignEvent,
        string workspaceRoot)
    {
        var content = binding.Descriptor.ContentAccess.CanReadToolContent;
        return BuildBoundedPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", foreignEvent);
            writer.WriteString("hook_event_name", foreignEvent);
            writer.WriteString("session_id", notification.SessionId.ToString("N"));
            writer.WriteString("sessionId", notification.SessionId.ToString("N"));
            if (notification.RunId is { } runId)
            {
                writer.WriteString("run_id", runId.ToString("N"));
                writer.WriteString("runId", runId.ToString("N"));
            }

            writer.WriteString("cwd", workspaceRoot);
            if (notification.Status is { } status) writer.WriteString("status", status);
            if (notification.CallId is { } callId)
            {
                writer.WriteString("call_id", callId.ToString("N"));
                writer.WriteString("callId", callId.ToString("N"));
            }

            if (notification.Tool is { } tool)
            {
                writer.WriteString("tool_name", tool);
                writer.WriteString("tool", tool);
            }

            if (content && notification.Arguments is { } arguments)
            {
                WriteJsonValue(writer, "arguments", arguments, include: true);
                WriteJsonValue(writer, "tool_input", arguments, include: true);
            }

            if (content && notification.Result is { } result)
            {
                WriteJsonValue(writer, "result", result, include: true);
                WriteJsonValue(writer, "tool_response", result, include: true);
            }

            WriteLifecycleFields(writer, notification);
            writer.WriteEndObject();
        }, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", foreignEvent);
            writer.WriteString("hook_event_name", foreignEvent);
            writer.WriteString("session_id", notification.SessionId.ToString("N"));
            writer.WriteString("sessionId", notification.SessionId.ToString("N"));
            writer.WriteString("cwd", workspaceRoot);
            writer.WriteBoolean("truncated", true);
            if (notification.Tool is { } tool) writer.WriteString("tool_name", tool);
            WriteLifecycleFields(writer, notification);
            writer.WriteEndObject();
        });
    }

    private static void WriteLifecycleFields(Utf8JsonWriter writer, AgentLifecycleEvent notification)
    {
        if (notification.ChildSessionId is { } childSession)
        {
            writer.WriteString("child_session_id", childSession.ToString("N"));
            writer.WriteString("childSessionId", childSession.ToString("N"));
        }

        if (notification.ChildRunId is { } childRun)
        {
            writer.WriteString("child_run_id", childRun.ToString("N"));
            writer.WriteString("childRunId", childRun.ToString("N"));
        }

        if (notification.Profile is { } profile) writer.WriteString("profile", profile);
        if (notification.Trigger is { } trigger) writer.WriteString("trigger", trigger);
        if (notification.TurnCount is { } turnCount) writer.WriteNumber("turn_count", turnCount);
        if (notification.CutoffTurns is { } cutoff) writer.WriteNumber("cutoff_turns", cutoff);
        if (notification.RetainedTurns is { } retained) writer.WriteNumber("retained_turns", retained);
        if (notification.SummarizedTurns is { } summarized) writer.WriteNumber("summarized_turns", summarized);
        if (notification.SummaryCharacters is { } characters)
            writer.WriteNumber("summary_characters", characters);
    }

    private static JsonElement BuildUserPromptPayload(
        ExternalHookBinding binding,
        UserPromptSubmitEvaluateRequest request)
    {
        var canRead = binding.Descriptor.ContentAccess.CanReadUserInput;
        return BuildBoundedPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", "UserPromptSubmit");
            writer.WriteString("hook_event_name", "UserPromptSubmit");
            writer.WriteString("submission_id", request.SubmissionId);
            writer.WriteString("session_id", request.SessionId);
            writer.WriteString("sessionId", request.SessionId);
            if (request.WorkspaceRoot is { } root)
            {
                writer.WriteString("cwd", root);
                writer.WriteString("workspace_root", root);
            }

            if (request.TemplateName is { } template) writer.WriteString("template_name", template);
            writer.WriteNumber("attachment_count", request.AttachmentCount);
            if (canRead)
            {
                var text = LimitText(request.Text, ExternalHookMaximumContentCharacters);
                writer.WriteString("prompt", text);
                writer.WriteString("user_input", text);
            }

            writer.WriteEndObject();
        }, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", "UserPromptSubmit");
            writer.WriteString("hook_event_name", "UserPromptSubmit");
            writer.WriteString("session_id", request.SessionId);
            writer.WriteString("sessionId", request.SessionId);
            if (request.WorkspaceRoot is { } root) writer.WriteString("cwd", root);
            writer.WriteBoolean("truncated", true);
            writer.WriteEndObject();
        });
    }

    private static JsonElement BuildTurnStopPayload(
        ExternalHookBinding binding,
        AgentTurnStopRequest request,
        string workspaceRoot)
    {
        var canRead = binding.Descriptor.ContentAccess.CanReadAssistantOutput;
        return BuildBoundedPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", "Stop");
            writer.WriteString("hook_event_name", "Stop");
            writer.WriteString("session_id", request.SessionId.Value.ToString("N"));
            writer.WriteString("sessionId", request.SessionId.Value.ToString("N"));
            writer.WriteString("run_id", request.RunId.Value.ToString("N"));
            writer.WriteString("runId", request.RunId.Value.ToString("N"));
            writer.WriteString("run_kind", PromptRunKindName(request.RunKind));
            writer.WriteNumber("continuation_attempt", request.ContinuationAttempt);
            writer.WriteNumber("max_continuations", request.MaxContinuations);
            writer.WriteString("cwd", workspaceRoot);
            writer.WritePropertyName("tools_invoked");
            writer.WriteStartArray();
            foreach (var tool in request.ToolsInvoked.Take(64)) writer.WriteStringValue(tool);
            writer.WriteEndArray();
            if (canRead && request.AssistantText is { } assistant)
            {
                var text = LimitText(assistant, ExternalHookMaximumContentCharacters);
                writer.WriteString("last_assistant_message", text);
                writer.WriteString("assistant_text", text);
            }

            writer.WriteEndObject();
        }, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("event", "Stop");
            writer.WriteString("hook_event_name", "Stop");
            writer.WriteString("session_id", request.SessionId.Value.ToString("N"));
            writer.WriteString("run_id", request.RunId.Value.ToString("N"));
            writer.WriteString("cwd", workspaceRoot);
            writer.WriteBoolean("truncated", true);
            writer.WriteEndObject();
        });
    }

    private static string PromptRunKindName(AgentRunKind kind) =>
        kind == AgentRunKind.Root ? "root" : "subagent";

    private static JsonElement BuildBoundedPayload(
        Action<Utf8JsonWriter> writeFull,
        Action<Utf8JsonWriter> writeReduced)
    {
        var full = SerializePayload(writeFull);
        if (full.GetRawText().Length <= ExternalHookMaximumPayloadBytes) return full;
        var reduced = SerializePayload(writeReduced);
        if (reduced.GetRawText().Length <= ExternalHookMaximumPayloadBytes) return reduced;
        return SerializePayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("truncated", true);
            writer.WriteEndObject();
        });
    }

    private static JsonElement SerializePayload(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, string name, JsonElement value, bool include)
    {
        if (!include) return;
        var raw = value.GetRawText();
        writer.WritePropertyName(name);
        if (raw.Length <= 12_000)
        {
            value.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("truncated", true);
        writer.WriteString("preview", raw[..12_000]);
        writer.WriteEndObject();
    }
}
