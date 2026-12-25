using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Skills;

namespace Maieutics.Execution;

/// <summary>
///     Routes session-addressed operations to each session's owning <see cref="Workspace" />
///     and per-workspace <see cref="SkillCatalog" /> using canonical <c>workspaceRoot</c> paths.
///     Live sessions created through <see cref="MaieuticsAgentSessionManager.StartNew" /> bind a
///     managed or explicit workspace immediately; pre-existing unbound sessions allocate a new
///     managed workspace on first <see cref="Resolve" /> instead of sharing a global default.
///     In-memory session bindings are owned solely by <see cref="AgentSessionRegistry" />.
/// </summary>
internal sealed class SessionWorkspaceRouter(
    WorkspaceRegistry registry,
    WorkspaceSkillCatalogRegistry skillCatalogs,
    AgentSessionRegistry sessionRegistry)
{
    private readonly Lock _allocationGate = new();

    internal static SessionWorkspaceRouter Fixed(Workspace workspace, SkillCatalog? skillCatalog = null) =>
        new(
            WorkspaceRegistry.Fixed(workspace),
            WorkspaceSkillCatalogRegistry.Fixed(workspace.RootPath, skillCatalog),
            new AgentSessionRegistry(familiesRoot: null, storeFactory: null));

    internal WorkspaceRegistry Registry => registry;

    internal WorkspaceSkillCatalogRegistry SkillCatalogs => skillCatalogs;

    /// <summary>Resolves the workspace currently bound to <paramref name="sessionId" />, or null
    /// when no workspace is bound yet.</summary>
    internal Workspace? TryResolve(AgentSessionId? sessionId)
    {
        if (registry.FixedWorkspace is { } fixedWorkspace) return fixedWorkspace;
        if (sessionId is not { } addressed) return null;

        if (sessionRegistry.TryGetRecordedWorkspaceRoot(addressed) is { } boundRoot &&
            registry.TryGetByPath(boundRoot) is { } cached)
            return cached;

        if (sessionRegistry.FindSessionDescriptor(addressed) is { } descriptor)
        {
            var storedRoot = descriptor.WorkspaceRoot;
            if (!string.IsNullOrWhiteSpace(storedRoot) &&
                registry.TryGetByPath(storedRoot) is { } resolved)
            {
                sessionRegistry.RecordWorkspaceRootInMemory(addressed, resolved.RootPath);

                if (!string.Equals(storedRoot, resolved.RootPath, StringComparison.Ordinal) &&
                    string.Equals(
                        registry.CanonicalizeWorkspaceRoot(storedRoot),
                        resolved.RootPath,
                        StringComparison.Ordinal))
                {
                    sessionRegistry.CompareAndSetKnownWorkspaceRoot(
                        addressed,
                        storedRoot,
                        resolved.RootPath);
                }

                return resolved;
            }
        }

        return null;
    }

    /// <summary>Validates and resolves the workspace root bound to <paramref name="sessionId" />
    /// without creating a new managed workspace for an unbound session. Throws
    /// <see cref="InvalidOperationException" /> when a persisted session's recorded workspace root
    /// is missing or unavailable.</summary>
    internal string? TryResolveValidatedWorkspaceRoot(AgentSessionId sessionId)
    {
        if (TryResolve(sessionId) is { } existing) return existing.RootPath;
        if (sessionRegistry.FindSessionDescriptor(sessionId) is { WorkspaceRoot: { Length: > 0 } missingRoot })
            throw new InvalidOperationException(
                $"The workspace '{missingRoot}' bound to session '{sessionId}' is unavailable.");
        return null;
    }

    /// <summary>Resolves the workspace owning <paramref name="sessionId" />. An unbound session
    /// lazily allocates a new managed workspace under <see cref="WorkspaceRegistry.ManagedRoot" />
    /// and records it for persistence. A persisted session whose recorded workspace root is missing
    /// or unavailable fails closed instead of silently creating an orphan workspace; a session-less
    /// call fails closed unless this router wraps a single fixed test workspace.</summary>
    internal Workspace Resolve(AgentSessionId? sessionId)
    {
        if (TryResolve(sessionId) is { } existing) return existing;
        if (sessionId is not { } addressed)
            throw new InvalidOperationException(
                "No workspace is bound to this call; a session or explicit workspace root is required.");

        Workspace created;
        lock (_allocationGate)
        {
            if (TryResolve(addressed) is { } raced) return raced;
            if (sessionRegistry.FindSessionDescriptor(addressed) is { WorkspaceRoot: { Length: > 0 } missingRoot })
                throw new InvalidOperationException(
                    $"The workspace '{missingRoot}' bound to session '{addressed}' is unavailable.");

            created = registry.CreateManaged();
            sessionRegistry.RecordWorkspaceRootInMemory(addressed, created.RootPath);
        }

        sessionRegistry.RecordWorkspaceRoot(addressed, created.RootPath);
        return created;
    }

    /// <summary>Resolves the skill catalog for <paramref name="sessionId" />, falling back to the
    /// workspace-free catalog (user, plugin, built-in skills) when no workspace is bound.</summary>
    internal SkillCatalog ResolveSkillCatalog(AgentSessionId? sessionId)
    {
        return TryResolve(sessionId) is { } workspace
            ? skillCatalogs.GetCatalog(workspace.RootPath)
            : skillCatalogs.GetSharedCatalog();
    }

    internal Workspace BindWorkspaceRoot(
        AgentSessionId sessionId,
        string rootPath,
        string? label = null)
    {
        Workspace workspace;
        lock (_allocationGate)
        {
            workspace = registry.TryGetByPath(rootPath)
                        ?? registry.OpenOrCreateAtPath(rootPath, label);
            sessionRegistry.RecordWorkspaceRootInMemory(sessionId, workspace.RootPath);
        }

        sessionRegistry.RecordWorkspaceRoot(sessionId, workspace.RootPath);
        return workspace;
    }

    internal Workspace CreateAndBindManaged(
        AgentSessionId sessionId,
        string? name = null,
        string? label = null)
    {
        Workspace workspace;
        lock (_allocationGate)
        {
            workspace = registry.CreateManaged(name, label);
            sessionRegistry.RecordWorkspaceRootInMemory(sessionId, workspace.RootPath);
        }

        sessionRegistry.RecordWorkspaceRoot(sessionId, workspace.RootPath);
        return workspace;
    }

    internal string? TryGetWorkspaceRoot(AgentSessionId sessionId) => TryResolve(sessionId)?.RootPath;

    internal bool HasLiveBindingToWorkspace(string workspaceRoot, AgentSessionId? excludeSessionId = null) =>
        sessionRegistry.HasRecordedWorkspaceRoot(workspaceRoot, excludeSessionId);

    internal void ForgetSession(AgentSessionId sessionId) =>
        sessionRegistry.ForgetWorkspaceRoot(sessionId);
}

/// <summary>Adapts <see cref="SessionWorkspaceRouter" /> as <see cref="IPermissionVariableSource" />
/// without registering one instance under multiple service contracts.</summary>
internal sealed class WorkspacePermissionVariableSource(SessionWorkspaceRouter workspaces) : IPermissionVariableSource
{
    public string? GetVariable(string name) =>
        workspaces.TryResolve(null) is IPermissionVariableSource source ? source.GetVariable(name) : null;

    public string? GetVariable(string name, AgentSessionId? sessionId)
    {
        if (sessionId is { } addressed)
            _ = workspaces.TryResolveValidatedWorkspaceRoot(addressed);
        return workspaces.TryResolve(sessionId) is IPermissionVariableSource source
            ? source.GetVariable(name)
            : null;
    }
}
