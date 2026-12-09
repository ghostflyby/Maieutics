using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Frontend;

internal sealed class FrontendManagement(
    MaieuticsStatusProvider status,
    FrontendSessionService sessions,
    PermissionPolicyAcquirer permissions,
    IFrontendPluginManagement plugins,
    WorkspaceEditFunctions edits)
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
            snapshot.Runtime.Sandbox is { } sandbox
                ? new FrontendSandboxStatus(
                    sandbox.Mode,
                    sandbox.LauncherAvailable,
                    sandbox.Launcher,
                    sandbox.Detail)
                : null);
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
