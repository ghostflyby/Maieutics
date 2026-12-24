using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Permissions;
using Maieutics.Processes;
using Maieutics.Prompts;

namespace Maieutics.Frontend;

internal sealed class FrontendManagement(
    MaieuticsStatusProvider status,
    FrontendSessionService sessions,
    PermissionPolicyAcquirer permissions,
    IFrontendPluginManagement plugins,
    WorkspaceEditFunctions edits,
    RuntimePermissionLayers permissionLayers,
    PermissionOverrideRegistry overrides,
    IProcessSandboxPolicy sandboxPolicy,
    AgentToolApprovalMemory approvalMemory,
    SessionWorkspaceRouter workspaces,
    IMaieuticsMcpController mcp,
    MaieuticsAgentSessionManager sessionManager)
{
    internal FrontendWorkspaceList ListWorkspaces()
    {
        var items = workspaces.Registry.ListWorkspaces()
            .Select(static entry => ToWorkspaceInfo(entry.Info, entry.Workspace))
            .ToArray();
        return new FrontendWorkspaceList(workspaces.Registry.ManagedRoot, items);
    }

    internal FrontendWorkspaceInfo CreateOrOpenWorkspace(FrontendWorkspaceCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            Workspace workspace;
            if (!string.IsNullOrWhiteSpace(request.RootPath))
            {
                workspace = workspaces.Registry.OpenOrCreateAtPath(
                    request.RootPath,
                    request.Label,
                    request.EditorWorkspaceId);
            }
            else if (!string.IsNullOrWhiteSpace(request.EditorWorkspaceId))
            {
                workspace = workspaces.Registry.GetOrCreateForEditor(
                    request.EditorWorkspaceId,
                    request.Label);
            }
            else
            {
                workspace = workspaces.Registry.CreateManaged(
                    request.Name,
                    request.Label,
                    failIfExists: !string.IsNullOrWhiteSpace(request.Name));
            }

            var info = workspaces.Registry.TryGetInfo(workspace.RootPath)
                       ?? new WorkspaceInfo(
                           workspace.RootPath,
                           Path.GetFileName(workspace.RootPath),
                           workspaces.Registry.IsManagedPath(workspace.RootPath),
                           request.EditorWorkspaceId,
                           DateTimeOffset.UtcNow);
            return ToWorkspaceInfo(info, workspace);
        }
        catch (Exception exception) when (
            exception is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_write_forbidden", exception.Message);
        }
    }

    internal FrontendWorkspaceInfo MountWorkspaceProject(string workspaceRoot, string path, string? alias)
    {
        var workspace = workspaces.Registry.TryGetByPath(workspaceRoot)
                        ?? throw new FrontendFailureException(
                            FrontendErrors.NotFound,
                            $"No registered workspace matches '{workspaceRoot}'.");
        try
        {
            workspace.OpenLink(path, alias);
        }
        catch (Exception exception) when (
            exception is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_write_forbidden", exception.Message);
        }

        var info = workspaces.Registry.TryGetInfo(workspace.RootPath)
                   ?? new WorkspaceInfo(
                       workspace.RootPath,
                       Path.GetFileName(workspace.RootPath),
                       workspaces.Registry.IsManagedPath(workspace.RootPath),
                       null,
                       DateTimeOffset.UtcNow);
        return ToWorkspaceInfo(info, workspace);
    }

    internal FrontendWorkspaceInfo UnmountWorkspaceProject(string workspaceRoot, string name)
    {
        var workspace = workspaces.Registry.TryGetByPath(workspaceRoot)
                        ?? throw new FrontendFailureException(
                            FrontendErrors.NotFound,
                            $"No registered workspace matches '{workspaceRoot}'.");
        try
        {
            workspace.CloseLink(name);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_write_forbidden", exception.Message);
        }

        var info = workspaces.Registry.TryGetInfo(workspace.RootPath)
                   ?? new WorkspaceInfo(
                       workspace.RootPath,
                       Path.GetFileName(workspace.RootPath),
                       workspaces.Registry.IsManagedPath(workspace.RootPath),
                       null,
                       DateTimeOffset.UtcNow);
        return ToWorkspaceInfo(info, workspace);
    }

    private static FrontendWorkspaceInfo ToWorkspaceInfo(WorkspaceInfo info, Workspace workspace)
    {
        var snapshot = workspace.Capture();
        var projects = snapshot.Links;
        return new FrontendWorkspaceInfo(
            info.RootPath,
            info.Label,
            info.Managed,
            info.EditorWorkspaceId,
            info.CreatedUtc,
            projects?.Records.Take(256).Select(project => new FrontendProject(
                project.Name,
                project.Target,
                projects.HealthByName.GetValueOrDefault(project.Name)?.State.ToString() ?? "Unknown")).ToArray() ?? []);
    }

    internal FrontendManagementSnapshot Capture(string sessionId)
    {
        var session = sessions.DescribeSession(sessionId);
        if (!AgentSessionId.TryParse(session.Id, out var id))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid session id.");
        var workspaceSnapshot = workspaces.Resolve(id).Capture();
        var snapshot = status.Capture(id);
        var policy = permissions.Acquire(WorkspacePermissionSurface.ModelToolBaseline(workspaceSnapshot, permissions.Preset), id);
        var projects = workspaceSnapshot.Links;
        return new(
            snapshot.Runtime.Version, snapshot.Runtime.LastReload.Outcome.ToString(),
            snapshot.Runtime.LastReload.Attempt,
            new(session.OverrideProfileId, session.EffectiveProfileId),
            workspaceSnapshot.RootPath,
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
            ToSandbox(sandboxPolicy.GetStatus(id)),
            ToPromptOrchestration(sessionManager, id),
            snapshot.SubagentProfiles?
                .Select(static profile => new FrontendSubagentProfile(
                    profile.Name, profile.Source, profile.IsBuiltIn, profile.Enabled))
                .ToArray());
    }

    private static FrontendPromptOrchestration ToPromptOrchestration(
        MaieuticsAgentSessionManager manager,
        AgentSessionId sessionId)
    {
        var contributors = manager.PromptOrchestrator.DescribeContributors()
            .Select(static contributor => new FrontendPromptContributor(
                contributor.Id,
                contributor.Source,
                contributor.SourceKind.ToString(),
                PromptPhases.ToWireName(contributor.Phase),
                contributor.Priority,
                contributor.Enabled,
                contributor.MaxCharacters))
            .ToArray();
        var report = manager.PromptReports.Get(sessionId);
        return new FrontendPromptOrchestration(
            contributors,
            report is null
                ? null
                : new FrontendPromptReport(
                    report.ComposedAt,
                    report.RunKind,
                    report.BaseCharacters,
                    report.TotalCharacters,
                    report.MaxInstructionCharacters,
                    [.. report.Entries.Select(static entry => new FrontendPromptEntryReport(
                        entry.Id,
                        entry.Source,
                        entry.Name,
                        entry.SourceKind.ToString(),
                        PromptPhases.ToWireName(entry.Phase),
                        entry.EffectivePriority,
                        entry.Status.ToString(),
                        entry.Reason,
                        entry.Characters,
                        entry.Truncated))]));
    }

    /// <summary>Mounts one external directory as a managed project link and answers the
    /// refreshed management snapshot.</summary>
    /// <exception cref="FrontendFailureException">The session id is unknown
    /// (<c>not_found</c>) or the target is invalid, missing, or already bound to a
    /// different project (<c>invalid_request</c>).</exception>
    internal FrontendManagementSnapshot MountProject(string sessionId, string path, string? alias)
    {
        var id = ResolveSession(sessionId);
        try
        {
            workspaces.Resolve(id).OpenLink(path, alias);
        }
        catch (Exception exception) when (
            exception is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_write_forbidden", exception.Message);
        }

        return Capture(sessionId);
    }

    /// <summary>Removes one managed project link by name and answers the refreshed
    /// management snapshot.</summary>
    /// <exception cref="FrontendFailureException">The session id or project name is unknown
    /// (<c>not_found</c>) or the link cannot be removed (<c>workspace_write_forbidden</c>).</exception>
    internal FrontendManagementSnapshot UnmountProject(string sessionId, string name)
    {
        var id = ResolveSession(sessionId);
        try
        {
            workspaces.Resolve(id).CloseLink(name);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.NotFound, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_write_forbidden", exception.Message);
        }

        return Capture(sessionId);
    }

    /// <summary>Re-runs plugin MCP discovery and reconnects every server, then answers the
    /// refreshed management snapshot.</summary>
    /// <exception cref="FrontendFailureException">The session id is unknown or no plugin host
    /// serves MCP in this process (<c>mcp_reload_unavailable</c>).</exception>
    internal async Task<FrontendManagementSnapshot> ReloadMcpAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        _ = sessions.DescribeSession(sessionId);
        if (!await mcp.ReloadMcpServersAsync(cancellationToken).ConfigureAwait(false))
            throw new FrontendFailureException(
                "mcp_reload_unavailable", "No plugin host serves MCP servers in this process.");
        return Capture(sessionId);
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
        var workspaceSnapshot = workspaces.Resolve(sessionId).Capture();
        var preset = permissions.Preset;
        var effective = permissions.Acquire(
            WorkspacePermissionSurface.ModelToolBaseline(workspaceSnapshot, preset), sessionId);
        return FrontendPermissionReportBuilder.Build(
            sessionId,
            effective,
            workspaceSnapshot,
            preset,
            permissionLayers.ConfiguredPreset,
            permissionLayers.PresetOverride is not null,
            permissionLayers);
    }

    private void ApplyPresetSelection(FrontendPermissionUpdateRequest request)
    {
        if (request.ResetPreset)
        {
            permissionLayers.SetPresetOverride(null);
            return;
        }

        if (request.Preset is not { } value) return;
        if (!PermissionPresets.TryParse(value, out var preset))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "The permission preset must be read-only, workspace-write, or full-access.");
        permissionLayers.SetPresetOverride(preset);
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
            permissions.Acquire(new PermissionLayer { Kinds = composed.Kinds }, sessionId);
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
            [.. approvalMemory.Snapshot(id).Select(static allowance => new FrontendApproval(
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

    internal FrontendSandboxStatus SandboxStatus(string? sessionId = null)
    {
        AgentSessionId? addressed = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
            addressed = ResolveSession(sessionId);
        return ToSandbox(sandboxPolicy.GetStatus(addressed));
    }

    internal FrontendPluginStatus[] SetPluginsEnabled(bool enabled, string? workspaceRoot = null)
    {
        plugins.SetEnabled(enabled, workspaceRoot);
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
        var workspace = workspaces.Resolve(id).Capture();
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

    internal FrontendCheckpointSummary[] ReadCheckpoints(string sessionId, string? runId)
    {
        AgentRunId? run = null;
        if (runId is not null)
        {
            if (!Guid.TryParseExact(runId, "N", out var parsed) || parsed == Guid.Empty)
                throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid run id.");
            run = new AgentRunId(parsed);
        }
        var id = ResolveSession(sessionId);
        return edits.Checkpoints.ReadSummaries(id, run)
            .Where(summary => summary.SessionId == id || sessions.HasCommittedRun(sessionId, summary.RunId))
            .Select(ToCheckpoint)
            .ToArray();
    }

    internal async Task<FrontendCheckpointReview> ReviewCheckpointAsync(
        string sessionId,
        Guid checkpointId,
        CancellationToken cancellationToken)
    {
        var (id, review) = ResolveCheckpoint(sessionId, checkpointId);
        var workspace = workspaces.Resolve(id).Capture();
        var git = await WorkspaceGitProbe.InspectAsync(workspace,
            review.Files.Select(static file => file.PhysicalPath).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        return new FrontendCheckpointReview(
            ToCheckpoint(review.Summary),
            review.Files.Select(ToCheckpointFile).ToArray(),
            ToGit(git));
    }

    internal async Task<FrontendCheckpointRestoreResponse> RestoreCheckpointAsync(
        string sessionId,
        Guid checkpointId,
        string expectedRevision,
        CancellationToken cancellationToken)
    {
        var (id, review) = ResolveCheckpoint(sessionId, checkpointId);
        using var reservation = sessions.ReserveWorkspaceMutation(id);
        using var owner = review.Summary.SessionId == id
            ? null
            : sessions.ReserveWorkspaceMutation(review.Summary.SessionId);
        var restored = await RestoreCheckpointFilesAsync(id, checkpointId, expectedRevision, cancellationToken)
            .ConfigureAwait(false);

        var workspace = workspaces.Resolve(id).Capture();
        var git = await WorkspaceGitProbe.InspectAsync(workspace,
            restored.Files.Select(static file => file.PhysicalPath).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        return new FrontendCheckpointRestoreResponse(ToCheckpoint(restored.Summary), ToGit(git));
    }

    internal async Task<FrontendForkResponse> ForkWithCheckpointAsync(
        string sessionId,
        FrontendForkRequest request,
        FrontendCheckpointForkRequest checkpoint,
        CancellationToken cancellationToken)
    {
        if (checkpoint.Id == Guid.Empty || string.IsNullOrWhiteSpace(checkpoint.ExpectedRevision) ||
            request.Seq.HasValue || !Guid.TryParse(request.RunId, out var run))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest,
                "A checkpoint fork requires the checkpoint id and revision and its committed run id.");

        var (id, review) = ResolveCheckpoint(sessionId, checkpoint.Id);
        if (review.Summary.RunId.Value != run || !sessions.HasCommittedRun(sessionId, review.Summary.RunId))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest,
                "The checkpoint must match the committed turn before which the session is forked.");

        using var reservation = sessions.ReserveWorkspaceMutation(id);
        using var owner = review.Summary.SessionId == id
            ? null
            : sessions.ReserveWorkspaceMutation(review.Summary.SessionId);

        AgentSessionId fork = default;
        await RestoreCheckpointFilesAsync(id, checkpoint.Id, checkpoint.ExpectedRevision, cancellationToken,
            () => fork = sessions.CreateFork(sessionId, request, cancellationToken)).ConfigureAwait(false);
        return sessions.DescribeFork(fork);
    }

    private async Task<WorkspaceCheckpointReview> RestoreCheckpointFilesAsync(
        AgentSessionId sessionId,
        Guid checkpointId,
        string expectedRevision,
        CancellationToken cancellationToken,
        Action? commit = null)
    {
        try
        {
            return await edits.RestoreCheckpointAsync(sessionId, checkpointId, expectedRevision, cancellationToken, commit)
                .ConfigureAwait(false);
        }
        catch (WorkspaceException exception)
        {
            throw new FrontendFailureException(exception.Code, exception.Message);
        }
        catch (AgentToolException exception)
        {
            throw new FrontendFailureException(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FrontendFailureException("workspace_checkpoint_restore_failed",
                "The workspace checkpoint could not be restored.");
        }
    }

    internal async Task<FrontendGitStatus> WorkspaceGitStatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        var id = ResolveSession(sessionId);
        var workspace = workspaces.Resolve(id).Capture();
        var git = await WorkspaceGitProbe.InspectAsync(workspace, [], cancellationToken).ConfigureAwait(false);
        return ToGit(git);
    }

    private (AgentSessionId Session, WorkspaceCheckpointReview Review) ResolveCheckpoint(
        string sessionId, Guid checkpointId)
    {
        var id = ResolveSession(sessionId);
        var review = edits.Checkpoints.Read(checkpointId) ??
            throw new FrontendFailureException(FrontendErrors.NotFound,
                "This workspace checkpoint is no longer retained.");
        if (review.Summary.SessionId != id && !sessions.HasCommittedRun(sessionId, review.Summary.RunId))
            throw new FrontendFailureException(FrontendErrors.NotFound,
                "This workspace checkpoint does not belong to the addressed session.");
        return (id, review);
    }

    private static FrontendCheckpointSummary ToCheckpoint(WorkspaceCheckpointSummary checkpoint) => new(
        checkpoint.Id.ToString("N"),
        checkpoint.RunId.ToString(),
        checkpoint.CreatedAt.ToString("O"),
        checkpoint.Complete,
        checkpoint.IncompleteReason,
        checkpoint.FileCount,
        checkpoint.TotalBytes,
        checkpoint.Restored,
        checkpoint.Revision);

    private static FrontendCheckpointFile ToCheckpointFile(WorkspaceCheckpointFile file) => new(
        file.Path,
        file.BeforeRevision,
        file.AfterRevision,
        file.CanRestore,
        file.Diff,
        file.DiffTruncated,
        file.BeforePreview,
        file.AfterPreview,
        file.PreviewTruncated);

    private static FrontendGitStatus ToGit(WorkspaceGitStatus status) => new(
        status.Available,
        status.Detail,
        status.Repositories.Select(static repository => new FrontendGitRepository(
            repository.Root,
            repository.Name,
            repository.Clean,
            repository.Truncated,
            repository.Branch,
            repository.Ahead,
            repository.Behind,
            repository.Affected.Select(static path => new FrontendGitPath(
                path.Path, path.Status, path.Staged, path.Unstaged, path.Untracked, path.Conflicted)).ToArray()))
            .ToArray());

    private AgentSessionId ResolveSession(string sessionId) =>
        AgentSessionId.TryParse(sessions.DescribeSession(sessionId).Id, out var id) ? id :
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid session id.");

    private static FrontendFileChange ToFile(WorkspaceChange file) => new(file.Id.ToString("N"), file.RunId.ToString(),
        file.Path, file.BeforeRevision, file.AfterRevision, file.CanRevert && !file.Reverted, file.Reverted);
}
