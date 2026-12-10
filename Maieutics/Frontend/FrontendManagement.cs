using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Processes;

namespace Maieutics.Frontend;

internal sealed class FrontendManagement(
    MaieuticsStatusProvider status,
    FrontendSessionService sessions,
    PermissionPolicyAcquirer permissions,
    IFrontendPluginManagement plugins,
    WorkspaceEditFunctions edits,
    IMaieuticsRuntimeConfiguration runtime,
    PermissionOverrideRegistry overrides,
    IProcessSandboxPolicy sandboxPolicy,
    AgentToolApprovalMemory approvalMemory)
{
    internal FrontendManagementSnapshot Capture(string sessionId)
    {
        var session = sessions.DescribeSession(sessionId);
        if (!AgentSessionId.TryParse(session.Id, out var id))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid session id.");
        var snapshot = status.Capture();
        var policy = permissions.Acquire(WorkspacePermissionSurface.ModelToolBaseline(snapshot.Workspace, permissions.Preset), id);
        var projects = snapshot.Workspace.Links;
        return new(
            snapshot.Runtime.Version, snapshot.Runtime.LastReload.Outcome.ToString(),
            snapshot.Runtime.LastReload.Attempt,
            new(session.OverrideProfileId, session.EffectiveProfileId),
            snapshot.Workspace.RootPath,
            projects?.Records.Take(256).Select(project => new FrontendProject(
                project.Name, project.Target, projects.HealthByName.GetValueOrDefault(project.Name)?.State.ToString() ??
                    "Unknown")).ToArray() ?? [],
            snapshot.McpServers.Take(256).Select(server => new FrontendMcpStatus(
                server.Id, server.Transport, server.State.ToString(), server.Tools.Count(tool => tool.Available),
                server.Tools.Count)).ToArray(),
            policy.Kinds.OrderBy(pair => pair.Key).Select(pair => new FrontendPermissionStatus(
                PermissionKinds.GetName(pair.Key), pair.Value.AllowAll, pair.Value.DenyAll,
                pair.Value.Allow.Count, pair.Value.Deny.Count)).ToArray(),
            snapshot.Plugins.State.ToString(),
            plugins.GetStatus(),
            ToSandbox(sandboxPolicy.GetStatus()));
    }

    internal FrontendPluginDeclaration Review(string pluginId)
    {
        var review = plugins.Review(pluginId) ??
            throw new FrontendFailureException(FrontendErrors.NotFound, "No discovered plugin matches this id.");
        if (review.Proposed.Length > 512 || review.Approved is { Length: > 512 } ||
            review.Proposed.Concat(review.Approved ?? []).Any(item => item.Name.Length + (item.Value?.Length ?? 0) > 2048))
            throw new FrontendFailureException("plugin_declaration_too_large", "This declaration exceeds the review limit.");
        return review;
    }

    internal async Task<FrontendPluginDeclaration> ApproveAsync(
        string pluginId, string fingerprint, CancellationToken cancellationToken)
    {
        if (fingerprint is not { Length: 64 } || !fingerprint.All(char.IsAsciiHexDigitUpper))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "A reviewed declaration fingerprint is required.");
        _ = Review(pluginId);
        await plugins.ApproveAsync(pluginId, fingerprint, cancellationToken).ConfigureAwait(false);
        return Review(pluginId);
    }

    internal FrontendPermissionReport Permissions(string sessionId) =>
        BuildPermissions(ResolveSession(sessionId));

    internal FrontendPermissionReport UpdatePermissions(string sessionId, FrontendPermissionUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = ResolveSession(sessionId);
        ApplyPresetSelection(request);
        if (request.Session is { } sessionUpdate) ApplySessionOverride(id, sessionUpdate);
        return BuildPermissions(id);
    }

    private FrontendPermissionReport BuildPermissions(AgentSessionId sessionId)
    {
        var snapshot = status.Capture();
        var preset = permissions.Preset;
        var effective = permissions.Acquire(
            WorkspacePermissionSurface.ModelToolBaseline(snapshot.Workspace, preset), sessionId);
        return FrontendPermissionReportBuilder.Build(
            sessionId,
            effective,
            snapshot.Workspace,
            preset,
            runtime.ConfiguredPermissionPreset,
            runtime.PermissionPresetOverride is not null,
            (IPermissionLayerSource)runtime);
    }

    private void ApplyPresetSelection(FrontendPermissionUpdateRequest request)
    {
        if (request.ResetPreset)
        {
            runtime.SetPermissionPreset(null);
            return;
        }

        if (request.Preset is not { } value) return;
        if (!PermissionPresets.TryParse(value, out var preset))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "The permission preset must be read-only, workspace-write, or full-access.");
        runtime.SetPermissionPreset(preset);
    }

    /// <summary>Applies one session-override edit: removals first, then additions, over the
    /// session's current layer. The resulting layer is composed and acquired once before it is
    /// stored, so an empty, relative path, stray '*', comma-bearing, or unresolvable pattern
    /// fails the request instead of a later launch. Clearing the last rule drops the layer, so
    /// the report's session-override flag reflects reality.</summary>
    private void ApplySessionOverride(AgentSessionId sessionId, FrontendPermissionSessionUpdate update)
    {
        if ((update.Allow?.Length ?? 0) > 256 || (update.Deny?.Length ?? 0) > 256 ||
            (update.RemoveAllow?.Length ?? 0) > 256 || (update.RemoveDeny?.Length ?? 0) > 256)
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest, "At most 256 permission patterns are accepted per request.");
        var kinds = new Dictionary<PermissionKind, MutableRules>();
        if (!update.Clear && overrides.TryGet(sessionId) is { } current)
        {
            foreach (var (kind, rules) in current.Kinds)
            {
                kinds[kind] = new MutableRules
                {
                    AllowAll = rules.AllowAll,
                    DenyAll = rules.DenyAll,
                    Allow = [.. rules.Allow],
                    Deny = [.. rules.Deny]
                };
            }
        }

        Remove(update.RemoveAllow, deny: false);
        Remove(update.RemoveDeny, deny: true);
        Add(update.Allow, deny: false);
        Add(update.Deny, deny: true);

        var layer = new PermissionLayer
        {
            Kinds = kinds
                .Where(static pair => pair.Value.AllowAll || pair.Value.DenyAll ||
                                      pair.Value.Allow.Count > 0 || pair.Value.Deny.Count > 0)
                .ToDictionary(
                    static pair => pair.Key,
                    static pair => new PermissionKindRules
                    {
                        AllowAll = pair.Value.AllowAll,
                        DenyAll = pair.Value.DenyAll,
                        Allow = pair.Value.Allow,
                        Deny = pair.Value.Deny
                    })
        };
        if (layer.Kinds.Count == 0)
        {
            overrides.Clear(sessionId);
            return;
        }

        try
        {
            var composed = PermissionLayerStore.Build([layer], VariableTable.Expanded);
            permissions.Acquire(new PermissionLayer { Kinds = composed.Kinds });
        }
        catch (PermissionException exception)
        {
            throw new FrontendFailureException("permission_pattern_invalid", exception.Message);
        }

        overrides.Set(sessionId, layer);

        void Remove(FrontendPermissionPatternInput[]? inputs, bool deny)
        {
            foreach (var input in inputs ?? [])
            {
                var kind = ParseKind(input.Kind);
                if (!kinds.TryGetValue(kind, out var rules)) continue;
                (deny ? rules.Deny : rules.Allow).RemoveAll(
                    pattern => string.Equals(pattern, input.Pattern, StringComparison.Ordinal));
            }
        }

        void Add(FrontendPermissionPatternInput[]? inputs, bool deny)
        {
            foreach (var input in inputs ?? [])
            {
                var kind = ParseKind(input.Kind);
                ValidatePattern(kind, input.Pattern);
                if (!kinds.TryGetValue(kind, out var rules))
                {
                    rules = new MutableRules();
                    kinds.Add(kind, rules);
                }

                var patterns = deny ? rules.Deny : rules.Allow;
                if (!patterns.Contains(input.Pattern, StringComparer.Ordinal)) patterns.Add(input.Pattern);
            }
        }
    }

    private static PermissionKind ParseKind(string kind)
    {
        if (!PermissionKinds.TryParse(kind, out var parsed))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "The permission kind must be read, write, net, env, run, ffi, sys, import, or instructions.");
        return parsed;
    }

    private static void ValidatePattern(PermissionKind kind, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 4_096 || pattern.Contains('\0'))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "A permission pattern must be a non-empty value of at most 4096 characters.");
        if (PermissionKinds.IsFilePathKind(kind) &&
            !Path.IsPathRooted(pattern) &&
            !pattern.StartsWith("${", StringComparison.Ordinal))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                $"The {PermissionKinds.GetName(kind)} pattern '{pattern}' is relative; path patterns " +
                "must be absolute or use a ${env.*}/${var.*} token.");
    }

    internal FrontendApprovalList Approvals(string sessionId)
    {
        var id = ResolveSession(sessionId);
        return new FrontendApprovalList(
            [.. approvalMemory.Snapshot(id).Take(256).Select(static allowance => new FrontendApproval(
                ApprovalId(allowance),
                allowance.Tool,
                allowance.Classification is { } classification
                    ? new FrontendApprovalClassification(classification.ReadOnly, classification.Destructive)
                    : null,
                allowance.Scope is { } scope ? new FrontendApprovalScope(scope.Kind, scope.Value) : null))]);
    }

    internal bool RevokeApproval(string sessionId, string approvalId)
    {
        var id = ResolveSession(sessionId);
        var allowance = approvalMemory.Snapshot(id)
            .FirstOrDefault(candidate => string.Equals(ApprovalId(candidate), approvalId, StringComparison.Ordinal));
        return allowance is not null &&
               approvalMemory.Revoke(id, allowance.Tool, allowance.Classification, allowance.Scope);
    }

    internal FrontendSandboxStatus SandboxStatus() => ToSandbox(sandboxPolicy.GetStatus());

    internal FrontendPluginStatus[] SetPluginsEnabled(bool enabled)
    {
        plugins.SetEnabled(enabled);
        return plugins.GetStatus();
    }

    internal async Task<FrontendPluginDeclaration> RevokePluginAsync(
        string pluginId, CancellationToken cancellationToken)
    {
        _ = Review(pluginId);
        await plugins.RevokeAsync(pluginId, cancellationToken).ConfigureAwait(false);
        return Review(pluginId);
    }

    private static string ApprovalId(AgentToolApprovalAllowance allowance)
    {
        var canonical = string.Join('\n',
            allowance.SessionId.Value.ToString("N"),
            allowance.Tool,
            allowance.Classification is { } classification
                ? $"{classification.ReadOnly}/{classification.Destructive}"
                : "-",
            allowance.Scope is { } scope ? $"{scope.Kind}\n{scope.Value}" : "-");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static FrontendSandboxStatus ToSandbox(ProcessSandboxStatus sandbox) => new(
        sandbox.Mode,
        sandbox.LauncherAvailable,
        sandbox.Launcher,
        sandbox.Detail)
    {
        ReadMode = sandbox.ReadMode,
        WritableRoots = [.. sandbox.WritableRoots.Take(256)],
        ProtectedReadPaths = [.. sandbox.ProtectedReadPaths.Take(256)]
    };

    private sealed class MutableRules
    {
        internal bool AllowAll { get; init; }
        internal bool DenyAll { get; init; }
        internal List<string> Allow { get; init; } = [];
        internal List<string> Deny { get; init; } = [];
    }

    internal FrontendFileChange[] ReadChanges(string sessionId, string? runId)
    {
        AgentRunId? run = null;
        if (runId is not null)
        {
            if (!Guid.TryParseExact(runId, "N", out var parsed) || parsed == Guid.Empty)
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid run id.");
            run = new AgentRunId(parsed);
        }
        return edits.Changes.Read(ResolveSession(sessionId), run).Select(ToFile).ToArray();
    }

    internal FrontendFileReview ReviewChange(string sessionId, Guid fileId)
    {
        var id = ResolveSession(sessionId);
        var file = edits.Changes.Find(id, fileId) ??
            throw new FrontendFailureException(FrontendErrors.NotFound, "This file change is no longer retained.");
        var workspace = status.Capture().Workspace;
        var policy = permissions.Acquire(WorkspacePermissionSurface.ModelToolBaseline(workspace, permissions.Preset), id);
        if (!WorkspacePermissionSurface.IsAllowed(policy, PermissionKind.Read, file.PhysicalPath))
            throw new FrontendFailureException("workspace_read_forbidden", "The current workspace policy denies reading this file.");
        return new(ToFile(file), file.Diff?.Unified, file.Diff?.Truncated ?? false, file.BeforePreview,
            file.AfterPreview, file.PreviewTruncated);
    }

    internal async Task<FrontendFileChange> RevertChangeAsync(string sessionId, Guid fileId, string expectedRevision,
        CancellationToken cancellationToken)
    {
        try
        {
            return ToFile(await edits.RevertAsync(ResolveSession(sessionId), fileId, expectedRevision, cancellationToken)
                .ConfigureAwait(false));
        }
        catch (WorkspaceException exception)
        {
            throw new FrontendFailureException(exception.Code == "workspace_change_not_found" ?
                FrontendErrors.NotFound : exception.Code, exception.Message);
        }
        catch (AgentToolException exception)
        {
            throw new FrontendFailureException(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_review_unavailable", "The file could not be restored.");
        }
    }

    private AgentSessionId ResolveSession(string sessionId) =>
        AgentSessionId.TryParse(sessions.DescribeSession(sessionId).Id, out var id) ? id :
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid session id.");

    private static FrontendFileChange ToFile(WorkspaceChange file) => new(file.Id.ToString("N"), file.RunId.ToString(),
        file.Path, file.BeforeRevision, file.AfterRevision, file.CanRevert && !file.Reverted, file.Reverted);
}
