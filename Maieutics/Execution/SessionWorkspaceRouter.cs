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
internal sealed class SessionWorkspaceRouter
{
    private readonly Lock _allocationGate = new();
    private readonly WorkspaceRegistry? _registry;
    private readonly WorkspaceSkillCatalogRegistry? _skillCatalogs;
    private readonly AgentSessionRegistry? _sessionRegistry;
    private readonly Workspace? _fixedWorkspace;
    private readonly SkillCatalog? _fixedSkillCatalog;

    public SessionWorkspaceRouter(
        WorkspaceRegistry registry,
        WorkspaceSkillCatalogRegistry skillCatalogs,
        AgentSessionRegistry sessionRegistry)
    {
        _registry = registry;
        _skillCatalogs = skillCatalogs;
        _sessionRegistry = sessionRegistry;
    }

    private SessionWorkspaceRouter(Workspace fixedWorkspace, SkillCatalog? fixedSkillCatalog)
    {
        _fixedWorkspace = fixedWorkspace;
        _fixedSkillCatalog = fixedSkillCatalog;
    }

    internal static SessionWorkspaceRouter Fixed(Workspace workspace, SkillCatalog? skillCatalog = null) =>
        new(workspace, skillCatalog);

    internal WorkspaceRegistry Registry =>
        _registry ?? throw new InvalidOperationException("This fixed workspace router has no multi-workspace registry.");

    internal WorkspaceSkillCatalogRegistry SkillCatalogs =>
        _skillCatalogs ?? throw new InvalidOperationException("This fixed workspace router has no skill catalog registry.");

    /// <summary>Resolves the workspace currently bound to <paramref name="sessionId" />, or null
    /// when no workspace is bound yet.</summary>
    internal Workspace? TryResolve(AgentSessionId? sessionId)
    {
        if (_fixedWorkspace is { } fixedWorkspace) return fixedWorkspace;
        if (sessionId is not { } addressed || _sessionRegistry is null || _registry is null) return null;

        if (_sessionRegistry.TryGetRecordedWorkspaceRoot(addressed) is { } boundRoot &&
            _registry.TryGetByPath(boundRoot) is { } cached)
            return cached;

        if (_sessionRegistry.FindSessionDescriptor(addressed) is { } descriptor)
        {
            var storedRoot = descriptor.WorkspaceRoot;
            if (!string.IsNullOrWhiteSpace(storedRoot) &&
                _registry.TryGetByPath(storedRoot) is { } resolved)
            {
                _sessionRegistry.RecordWorkspaceRootInMemory(addressed, resolved.RootPath);

                if (!string.Equals(storedRoot, resolved.RootPath, StringComparison.Ordinal) &&
                    WorkspacePaths.Equals(_registry.CanonicalizeWorkspaceRoot(storedRoot), resolved.RootPath))
                {
                    _sessionRegistry.CompareAndSetKnownWorkspaceRoot(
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
        if (_sessionRegistry?.FindSessionDescriptor(sessionId) is { WorkspaceRoot: { Length: > 0 } missingRoot })
            throw new InvalidOperationException(
                $"The workspace '{missingRoot}' bound to session '{sessionId}' is unavailable.");
        return null;
    }

    /// <summary>Resolves the workspace owning <paramref name="sessionId" />. An unbound session
    /// lazily allocates a new managed workspace under <see cref="WorkspaceRegistry.ManagedRoot" />
    /// and records it for persistence. A persisted session whose recorded workspace root is missing
    /// or unavailable fails closed instead of silently creating an orphan workspace.</summary>
    internal Workspace Resolve(AgentSessionId? sessionId)
    {
        if (TryResolve(sessionId) is { } existing) return existing;
        if (sessionId is not { } addressed || _registry is null || _sessionRegistry is null)
            throw new InvalidOperationException(
                "No workspace is bound to this call; a session or explicit workspace root is required.");

        Workspace created;
        lock (_allocationGate)
        {
            if (TryResolve(addressed) is { } raced) return raced;
            if (_sessionRegistry.FindSessionDescriptor(addressed) is { WorkspaceRoot: { Length: > 0 } missingRoot })
                throw new InvalidOperationException(
                    $"The workspace '{missingRoot}' bound to session '{addressed}' is unavailable.");

            created = _registry.CreateManaged();
            _sessionRegistry.RecordWorkspaceRootInMemory(addressed, created.RootPath);
        }

        _sessionRegistry.RecordWorkspaceRoot(addressed, created.RootPath);
        return created;
    }

    /// <summary>Resolves the skill catalog for <paramref name="sessionId" />, falling back to the
    /// workspace-free catalog (user, plugin, built-in skills) when no workspace is bound.</summary>
    internal SkillCatalog ResolveSkillCatalog(AgentSessionId? sessionId)
    {
        if (_fixedWorkspace is not null)
            return _fixedSkillCatalog ?? SkillCatalog.CreateEmpty();

        return TryResolve(sessionId) is { } workspace
            ? SkillCatalogs.GetCatalog(workspace.RootPath)
            : SkillCatalogs.GetSharedCatalog();
    }

    internal Workspace BindWorkspaceRoot(
        AgentSessionId sessionId,
        string rootPath,
        string? label = null)
    {
        if (_fixedWorkspace is { } fixedWorkspace) return fixedWorkspace;
        if (_sessionRegistry is null)
            throw new InvalidOperationException("This workspace router has no session registry.");

        Workspace workspace;
        lock (_allocationGate)
        {
            workspace = Registry.TryGetByPath(rootPath)
                        ?? Registry.OpenOrCreateAtPath(rootPath, label);
            _sessionRegistry.RecordWorkspaceRootInMemory(sessionId, workspace.RootPath);
        }

        _sessionRegistry.RecordWorkspaceRoot(sessionId, workspace.RootPath);
        return workspace;
    }

    internal Workspace CreateAndBindManaged(
        AgentSessionId sessionId,
        string? name = null,
        string? label = null)
    {
        if (_fixedWorkspace is { } fixedWorkspace) return fixedWorkspace;
        if (_sessionRegistry is null)
            throw new InvalidOperationException("This workspace router has no session registry.");

        Workspace workspace;
        lock (_allocationGate)
        {
            workspace = Registry.CreateManaged(name, label);
            _sessionRegistry.RecordWorkspaceRootInMemory(sessionId, workspace.RootPath);
        }

        _sessionRegistry.RecordWorkspaceRoot(sessionId, workspace.RootPath);
        return workspace;
    }

    internal string? TryGetWorkspaceRoot(AgentSessionId sessionId) => TryResolve(sessionId)?.RootPath;

    internal T RunUnderAllocationLock<T>(Func<T> action)
    {
        lock (_allocationGate) return action();
    }

    internal void RecordWorkspaceRootInMemory(AgentSessionId sessionId, string workspaceRoot)
    {
        lock (_allocationGate)
        {
            _sessionRegistry?.RecordWorkspaceRootInMemory(sessionId, workspaceRoot);
        }
    }

    /// <summary>Deletes an empty managed workspace only when no other live or persisted session
    /// references it. Runs the persisted family DB scan outside locks, then re-checks in-memory
    /// references atomically under <see cref="_allocationGate" /> and the registry lock before
    /// deleting the directory. Workspace change notifications run outside the allocation lock.</summary>
    internal bool TryDeleteUnreferencedEmptyManaged(string workspaceRoot, AgentSessionId excludeSessionId)
    {
        if (_sessionRegistry is null || _registry is null) return false;
        if (!_registry.IsEmptyManagedCandidate(workspaceRoot)) return false;
        if (_sessionRegistry.HasRecordedWorkspaceRoot(workspaceRoot, excludeSessionId, _registry.CanonicalizeWorkspaceRoot))
            return false;
        if (_sessionRegistry.HasPersistedSessionReferencingWorkspace(workspaceRoot, excludeSessionId, _registry.CanonicalizeWorkspaceRoot))
            return false;

        bool removed;
        lock (_allocationGate)
        {
            removed = _registry.TryDeleteEmptyManaged(
                workspaceRoot,
                canDelete: () => !_sessionRegistry.HasRecordedWorkspaceRoot(
                    workspaceRoot,
                    excludeSessionId,
                    _registry.CanonicalizeWorkspaceRoot),
                notify: false);
        }

        if (removed) _registry.RaiseWorkspacesChanged();
        return removed;
    }

    internal void ForgetSession(AgentSessionId sessionId) =>
        _sessionRegistry?.ForgetWorkspaceRoot(sessionId);
}

/// <summary>Adapts <see cref="SessionWorkspaceRouter" /> and global custom permission variables
/// as <see cref="IPermissionVariableSource" /> without registering one instance under multiple
/// service contracts.</summary>
internal sealed class WorkspacePermissionVariableSource(
    SessionWorkspaceRouter workspaces,
    Func<IReadOnlyDictionary<string, string>>? customVariables = null) : IPermissionVariableSource
{
    public string? GetVariable(string name)
    {
        if (workspaces.TryResolve(null) is IPermissionVariableSource source &&
            source.GetVariable(name) is { } workspaceValue)
            return workspaceValue;
        return TryGetCustomVariable(name);
    }

    public string? GetVariable(string name, AgentSessionId? sessionId)
    {
        if (sessionId is { } addressed)
            _ = workspaces.TryResolveValidatedWorkspaceRoot(addressed);
        if (workspaces.TryResolve(sessionId) is IPermissionVariableSource source &&
            source.GetVariable(name) is { } workspaceValue)
            return workspaceValue;
        return TryGetCustomVariable(name);
    }

    private string? TryGetCustomVariable(string name) =>
        customVariables?.Invoke().TryGetValue(name, out var value) == true ? value : null;
}
