using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Memory;
using Maieutics.Persistence;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Commands;

/// <summary>One session's user-facing retention metadata.</summary>
internal readonly record struct SessionRetention(bool Archived, bool Pinned);

/// <summary>The optional editor workspace association recorded for one session.</summary>
internal sealed record SessionWorkspaceAssociation(string Id, string Label);

/// <summary>Outcome of deleting one session from the recovery surface.</summary>
internal enum SessionDeleteOutcome
{
    /// <summary>The session was removed from listings and addressing.</summary>
    Deleted,

    /// <summary>No stored or live session carries the identity.</summary>
    NotFound,

    /// <summary>Another stored session forks from this one, so its lineage prefix is still needed.</summary>
    HasChildren,

    /// <summary>The session is running; deleting it would strand the active run.</summary>
    Busy
}

/// <summary>One read-only projection of a session's title, descriptor, transcript and profile.</summary>
internal sealed record SessionReadSnapshot(
    AgentSessionId SessionId,
    AgentTranscript? Transcript,
    AgentSessionDescriptor? Descriptor,
    SessionTitleState Title,
    string? ProfileOverride);

/// <summary>
///     Owns the executable's live sessions: a bounded registry of <see cref="AgentSession" />
///     instances keyed by identity, created eagerly (<see cref="StartNew" />, fork) or lazily
///     (addressing a stored session resumes it first — <see cref="Resolve" />). Runs already
///     started keep executing against the session they began on. One mutating run per session
///     is enforced by the session itself (invariant 4), so distinct sessions run concurrently.
///     The <see cref="IAgentSession" /> implementation is the <em>foreground</em> view: the
///     most recently activated session (start / resume / fork move it; per-session addressing
///     does not), kept for process-level surfaces — status, legacy singular endpoints, and
///     session-blind commands.
///     With persistence enabled, every session belongs to one fork family and each family owns
///     exactly one <c>families/&lt;family-id&gt;/history.db</c>. Fork heads live in their root
///     ancestor's family file and reference the shared prefix turns instead of copying them
///     (ADR 0009); <see cref="ResolveFamily" /> locates the owning family for any member.
///     Family databases are opened lazily, cached, and disposed with the manager. Recovery is
///     manual only: nothing is restored until a cell or request names a stored session.
/// </summary>
internal sealed class MaieuticsAgentSessionManager : IAgentSession, IDisposable, IAsyncDisposable
{
    /// <summary>Bounded live set: the registry keeps at most this many sessions, evicting the
    /// least recently used ones that can still be lazily re-resumed from storage (zero-turn
    /// and persistence-less sessions are never evicted, since their state exists nowhere
    /// else). Eviction only drops the registry entry — in-flight runs keep their session.</summary>
    internal const int LiveSessionCapacity = 8;

    private readonly IAgentRunProfileProvider _profileProvider;
    private readonly IMaieuticsRunProfileProvider? _runProfileProvider;
    private readonly IMaieuticsModelProfileController? _modelProfiles;
    private readonly AgentSessionRegistry _sessionRegistry;
    private readonly bool _ownsSessionRegistry;
    private readonly IAgentObjectStore? _objectStore;
    private readonly IObjectReclaimer? _reclaimer;
    private readonly WorkspaceCheckpointStore? _checkpoints;
    private readonly AgentPlanStore? _plans;
    private readonly string? _viewSessionsRoot;
    private readonly string? _objectsRoot;
    private readonly ILogger<MaieuticsAgentSessionManager> _logger;
    private readonly AgentSubagentOptions? _subagents;
    private readonly AgentInteractionTools? _interactionTools;
    private readonly PromptOrchestrator _promptOrchestrator;
    private readonly CompactionPromptOrchestrator _compactionPromptOrchestrator;
    private readonly ISystemPromptSource? _systemPrompts;
    private readonly SessionWorkspaceRouter? _workspaces;
    private readonly Lock _gate = new();
    private readonly Lock[] _assignWorkspaceStripes = Enumerable.Range(0, 32).Select(static _ => new Lock()).ToArray();
    private readonly Dictionary<AgentSessionId, LiveSession> _live = [];
    internal const int FamilyConnectionCapacity = AgentSessionRegistry.FamilyConnectionCapacity;
    internal int OpenFamilyConnections => _sessionRegistry.OpenFamilyConnections;

    private IAgentSession _foreground;
    private readonly Dictionary<AgentSessionId, SessionTitleState> _volatileTitles = [];
    private readonly Dictionary<AgentSessionId, SessionRetention> _volatileRetention = [];
    private readonly Dictionary<AgentSessionId, SessionWorkspaceAssociation> _volatileWorkspaces = [];
    private TaskCompletionSource _profileChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MaieuticsAgentSessionManager(
        IMaieuticsRunProfileProvider profileProvider,
        AgentSessionRegistry sessionRegistry,
        IConfiguration configuration,
        ILogger<MaieuticsAgentSessionManager> logger,
        MaieuticsAgentPersistenceOptions persistence,
        AgentSubagentSettings subagentSettings,
        AgentRequestRegistry requestRegistry,
        WorkspaceFunctions workspaceFunctions,
        MemoryStore memory,
        WorkspaceCheckpointStore checkpoints,
        ISystemPromptSource systemPrompts,
        ICompactionPromptSource compactionPrompts,
        ISessionTitleSource sessionTitles,
        IMaieuticsRuntimeConfiguration runtimeConfiguration,
        IMaieuticsModelProfileController modelProfiles,
        IAgentViewSessionsRootPath viewSessionsRoot,
        IAgentObjectsRootPath objectsRoot,
        SessionWorkspaceRouter workspaces,
        AgentPlanStore plans,
        PromptCompositionReportStore promptReports,
        SubagentProfileRegistry subagentProfiles,
        AgentObjectStoreSlot objectStore)
        : this(
            profileProvider,
            sessionRegistry,
            ownsSessionRegistry: false,
            logger,
            persistence.Enabled ? objectStore.Store : null,
            persistence.Enabled ? objectStore.Store : null,
            persistence.Enabled ? viewSessionsRoot.AgentViewSessionsRoot : null,
            persistence.Enabled ? objectsRoot.AgentObjectsRoot : null,
            runtimeConfiguration,
            modelProfiles,
            profileProvider,
            subagentSettings.Options,
            skillCatalog: null,
            SessionTitleService.ValidateMode(configuration["Maieutics:Agent:Title:Mode"] ??
                (configuration.GetValue<bool?>("Maieutics:Agent:AutoTitle") == false ? "manual" : "auto")),
            systemPrompts,
            compactionPrompts,
            sessionTitles,
            new AgentRequestFunctions(
                requestRegistry,
                configuration.GetValue<bool?>("Maieutics:Agent:Interaction:HumanRequests") ?? true).Tools,
            workspaceFunctions.Functions.Single(static tool => tool.Name == "read_text"),
            memory,
            checkpoints,
            plans,
            workspaces,
            promptReports,
            subagentProfiles)
    {
    }

    internal MaieuticsAgentSessionManager(
        IAgentRunProfileProvider profileProvider,
        string? familiesRoot,
        Func<AgentSessionId, SqliteTranscriptStore>? storeFactory,
        ILogger<MaieuticsAgentSessionManager> logger,
        IAgentObjectStore? objectStore = null,
        IObjectReclaimer? reclaimer = null,
        string? viewSessionsRoot = null,
        string? objectsRoot = null,
        IMaieuticsRuntimeConfiguration? runtimeConfiguration = null,
        AgentSubagentOptions? subagents = null,
        SkillCatalog? skillCatalog = null,
        string titleMode = "manual",
        ISystemPromptSource? systemPrompts = null,
        AgentInteractionTools? interactionTools = null,
        AIFunction? readTextTool = null,
        MemoryStore? memory = null,
        WorkspaceCheckpointStore? checkpoints = null,
        AgentPlanStore? plans = null,
        PromptCompositionReportStore? promptReports = null,
        SubagentProfileRegistry? subagentProfiles = null,
        IMaieuticsModelProfileController? modelProfiles = null,
        IMaieuticsRunProfileProvider? runProfileProvider = null,
        ICompactionPromptSource? compactionPrompts = null,
        ISessionTitleSource? sessionTitles = null)
        : this(
            profileProvider,
            new AgentSessionRegistry(familiesRoot, storeFactory),
            ownsSessionRegistry: true,
            logger,
            objectStore,
            reclaimer,
            viewSessionsRoot,
            objectsRoot,
            runtimeConfiguration,
            modelProfiles,
            runProfileProvider ?? profileProvider as IMaieuticsRunProfileProvider,
            subagents,
            skillCatalog,
            titleMode,
            systemPrompts,
            compactionPrompts,
            sessionTitles ?? systemPrompts as ISessionTitleSource,
            interactionTools,
            readTextTool,
            memory,
            checkpoints,
            plans,
            workspaces: null,
            promptReports,
            subagentProfiles)
    {
    }

    private MaieuticsAgentSessionManager(
        IAgentRunProfileProvider profileProvider,
        AgentSessionRegistry sessionRegistry,
        bool ownsSessionRegistry,
        ILogger<MaieuticsAgentSessionManager> logger,
        IAgentObjectStore? objectStore,
        IObjectReclaimer? reclaimer,
        string? viewSessionsRoot,
        string? objectsRoot,
        IMaieuticsRuntimeConfiguration? runtimeConfiguration,
        IMaieuticsModelProfileController? modelProfiles,
        IMaieuticsRunProfileProvider? runProfileProvider,
        AgentSubagentOptions? subagents,
        SkillCatalog? skillCatalog,
        string titleMode,
        ISystemPromptSource? systemPrompts,
        ICompactionPromptSource? compactionPrompts,
        ISessionTitleSource? sessionTitles,
        AgentInteractionTools? interactionTools,
        AIFunction? readTextTool,
        MemoryStore? memory,
        WorkspaceCheckpointStore? checkpoints,
        AgentPlanStore? plans,
        SessionWorkspaceRouter? workspaces,
        PromptCompositionReportStore? promptReports,
        SubagentProfileRegistry? subagentProfiles)
    {
        _profileProvider = profileProvider;
        _sessionRegistry = sessionRegistry;
        _ownsSessionRegistry = ownsSessionRegistry;
        _modelProfiles = modelProfiles;
        _runProfileProvider = runProfileProvider;
        _objectStore = objectStore;
        _reclaimer = reclaimer;
        _checkpoints = checkpoints;
        _plans = plans;
        _viewSessionsRoot = viewSessionsRoot;
        _objectsRoot = objectsRoot;
        _logger = logger;
        _subagents = subagents;
        _interactionTools = interactionTools;
        _systemPrompts = systemPrompts;
        Titles = new SessionTitleService(
            this, titleMode, logger, sessionTitles, runtimeConfiguration);
        _workspaces = workspaces;
        _compactionPromptOrchestrator = new CompactionPromptOrchestrator(
            compactionPrompts, runtimeConfiguration, _logger);
        PromptReports = promptReports ?? new PromptCompositionReportStore();
        var contributors = new List<IPromptContributor>
        {
            new SessionTitlePromptContributor(),
            new SubagentTaskPromptContributor(),
            new OutputTargetFallbackPromptContributor(OutputTargetFallbackNeeded)
        };
        if (workspaces is not null) contributors.Add(new SkillsPromptContributor(workspaces, readTextTool));
        else if (skillCatalog is not null) contributors.Add(new SkillsPromptContributor(skillCatalog, readTextTool));
        if (memory is not null) contributors.Add(new MemoryPromptContributor(memory));
        if (systemPrompts is not null)
            contributors.Add(new PluginPromptContributor(systemPrompts, runtimeConfiguration));
        if (subagentProfiles is not null)
            contributors.Add(new SubagentProfilesPromptContributor(subagentProfiles));
        _promptOrchestrator = new PromptOrchestrator(contributors, runtimeConfiguration, PromptReports);
        _foreground = CreateLive(AgentSessionId.Create());
    }

    internal SessionTitleService Titles { get; }

    internal PromptCompositionReportStore PromptReports { get; }

    internal PromptOrchestrator PromptOrchestrator => _promptOrchestrator;

    private bool OutputTargetFallbackNeeded(string? workspaceRoot)
    {
        return _systemPrompts?.IsBuiltInPluginAvailable("builtin:output-target", workspaceRoot) != true;
    }

    private string? FamiliesRoot => _sessionRegistry.FamiliesRoot;

    public bool PersistenceEnabled => _sessionRegistry.PersistenceEnabled;

    /// <summary>Gets how many sessions are currently live. Exposed for diagnostics.</summary>
    public int LiveCount
    {
        get
        {
            lock (_gate)
            {
                return _live.Count;
            }
        }
    }

    /// <inheritdoc />
    public AgentSessionId Id => Foreground.Id;

    /// <inheritdoc />
    public bool IsRunInProgress => Foreground.IsRunInProgress;

    /// <inheritdoc />
    public Task<IAgentRun> StartTurnAsync(AgentTurn turn, CancellationToken cancellationToken = default)
    {
        return Foreground.StartTurnAsync(turn, cancellationToken);
    }

    /// <inheritdoc />
    public AgentTranscript GetTranscriptSnapshot()
    {
        return Foreground.GetTranscriptSnapshot();
    }

    public AgentContextUsage GetContextUsage(long? capacityTokens)
    {
        return Foreground.GetContextUsage(capacityTokens);
    }

    public Task<AgentCompactionResult> CompactHistoryAsync(
        string trigger,
        CancellationToken cancellationToken = default)
    {
        return Foreground.CompactHistoryAsync(trigger, cancellationToken);
    }

    public IDisposable SubscribeHistory(IAgentHistoryObserver observer)
    {
        return Foreground.SubscribeHistory(observer);
    }

    /// <summary>Compacts one addressed session's older history, resolving a stored session
    /// lazily. The addressing session never moves the foreground.</summary>
    internal Task<AgentCompactionResult> CompactSessionHistoryAsync(
        AgentSessionId sessionId,
        string trigger,
        CancellationToken cancellationToken)
    {
        return Resolve(sessionId).CompactHistoryAsync(trigger, cancellationToken);
    }

    /// <summary>Whether the session currently has a live instance, without creating one.</summary>
    public bool IsLive(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            return _live.ContainsKey(sessionId);
        }
    }

    /// <summary>Enumerates the identities of every currently live session. Used by the task
    /// plane's catalog, which lists live subagent runs across all sessions of the process
    /// (ADR 0028 decision 5).</summary>
    internal AgentSessionId[] ListLiveSessionIds()
    {
        lock (_gate)
        {
            return [.. _live.Keys];
        }
    }

    /// <summary>Resolves one live session, lazily resuming a stored one. Addressing a session
    /// never moves the foreground. Unknown sessions (or persistence disabled with no live
    /// match) fail typed.</summary>
    public IAgentSession Resolve(AgentSessionId sessionId)
    {
        var key = sessionId;
        lock (_gate)
        {
            if (_live.TryGetValue(key, out var existing))
            {
                existing.Touch();
                return existing.Session;
            }
        }

        if (!PersistenceEnabled)
        {
            throw new AgentSessionNotFoundException(sessionId);
        }

        // Resume outside the gate: opens family databases and loads transcripts.
        var familyId = ResolveFamily(sessionId) ?? throw new AgentSessionNotFoundException(sessionId);
        if (RequiredStore(familyId).IsSessionDeleted(sessionId))
            throw new AgentSessionNotFoundException(sessionId);
        var wrapper = CreateWrapper();
        var runtimeSession = AgentSession.Resume(
            ProviderFor(wrapper, sessionId),
            RequiredStore(familyId),
            sessionId,
            objectStore: _objectStore);

        IAgentSession restored = new TitledAgentSession(runtimeSession, this);
        lock (_gate)
        {
            if (_live.TryGetValue(key, out var raced))
            {
                raced.Touch();
                return raced.Session;
            }

            var entry = new LiveSession(restored, wrapper);
            _live[key] = entry;
            _sessionRegistry.RegisterLive(sessionId, runtimeSession);
            entry.Touch();
        }

        _logger.LogDebug("Resolved session {SessionId} from stored history.", sessionId);
        EnforceLiveCapacity(sessionId);
        return restored;
    }

    /// <summary>Replaces the foreground session with the stored session, lazily resuming it.
    /// Resuming the already-foreground identity is a no-op; in-flight runs continue against
    /// the session they started on.</summary>
    /// <exception cref="ArgumentException">Transcript persistence is disabled.</exception>
    /// <exception cref="AgentSessionNotFoundException">No family database holds the session.</exception>
    public AgentSessionId Resume(AgentSessionId sessionId)
    {
        if (!PersistenceEnabled)
        {
            lock (_gate)
            {
                if (_live.TryGetValue(sessionId, out var existing))
                {
                    MoveForegroundLocked(existing.Session);
                    _logger.LogDebug("Resumed session {SessionId} as the foreground.", sessionId);
                    return sessionId;
                }
            }

            throw new ArgumentException(
                "Transcript persistence is disabled; remove the --ephemeral opt-out (or Maieutics:Agent:Persistence:Enabled=false) to resume sessions.");
        }

        MoveForeground(Resolve(sessionId));
        _logger.LogDebug("Resumed session {SessionId} as the foreground.", sessionId);
        return sessionId;
    }

    /// <summary>Replaces the foreground session with a fresh one. The previous session stays
    /// live until evicted; its stored history remains.</summary>
    public AgentSessionId StartNew(
        SessionWorkspaceAssociation? workspace = null,
        string? workspaceRoot = null)
    {
        var sessionId = AgentSessionId.Create();
        var wrapper = CreateWrapper();
        var store = OpenStore(sessionId);
        var runtimeSession = new AgentSession(
            ProviderFor(wrapper, sessionId),
            transcriptStore: store,
            objectStore: _objectStore,
            sessionId: sessionId);
        IAgentSession session = new TitledAgentSession(runtimeSession, this);

        Workspace? boundWorkspace = null;
        if (_workspaces is not null)
        {
            boundWorkspace = !string.IsNullOrWhiteSpace(workspaceRoot)
                ? _workspaces.BindWorkspaceRoot(sessionId, workspaceRoot, label: workspace?.Label)
                : _workspaces.CreateAndBindManaged(sessionId, label: workspace?.Label);
        }

        if (workspace is not null)
        {
            if (store is not null)
            {
                if (!store.AssignWorkspace(sessionId, workspace.Id, workspace.Label, boundWorkspace?.RootPath))
                    throw new InvalidOperationException("The new session could not record its workspace association.");
            }
            else
            {
                lock (_gate) _volatileWorkspaces[sessionId] = workspace;
            }
        }
        else if (boundWorkspace is not null && store is not null)
        {
            store.EnsureWorkspaceRoot(sessionId, boundWorkspace.RootPath);
        }

        lock (_gate)
        {
            _live[sessionId] = new LiveSession(session, wrapper);
            _sessionRegistry.RegisterLive(sessionId, runtimeSession);
            MoveForegroundLocked(session);
        }

        _logger.LogDebug("Created session {SessionId}.", sessionId);
        EnforceLiveCapacity(sessionId);
        return sessionId;
    }

    /// <summary>Reads the editor workspace association recorded when the session was created,
    /// or <see langword="null" /> when the session is unassociated.</summary>
    internal SessionWorkspaceAssociation? GetSessionWorkspace(AgentSessionId sessionId)
    {
        if (PersistenceEnabled)
        {
            if (FindDescriptor(sessionId) is { WorkspaceId: { Length: > 0 } id } descriptor)
                return new SessionWorkspaceAssociation(
                    id,
                    descriptor.WorkspaceLabel is { Length: > 0 } label ? label : id);
            return null;
        }

        lock (_gate) return _volatileWorkspaces.GetValueOrDefault(sessionId);
    }

    /// <summary>Returns the resolved workspace root directory path bound to one session, or null
    /// when no workspace is bound yet.</summary>
    internal string? GetSessionWorkspaceRoot(AgentSessionId sessionId) =>
        _workspaces?.TryGetWorkspaceRoot(sessionId);

    /// <summary>Associates an unassociated session with an editor workspace without claiming
    /// sessions that already carry an association. Serializes per session stripe and validates/opens
    /// any requested workspace root before committing so a rejected path never leaves a half-bound
    /// session.</summary>
    internal bool AssignWorkspace(
        AgentSessionId sessionId,
        SessionWorkspaceAssociation workspace,
        string? workspaceRoot = null)
    {
        string? previousRoot;
        string? boundRoot;

        var stripe = _assignWorkspaceStripes[(uint)sessionId.GetHashCode() % (uint)_assignWorkspaceStripes.Length];
        lock (stripe)
        {
            previousRoot = _workspaces?.TryGetWorkspaceRoot(sessionId);
            var assignment = _workspaces?.RunUnderAllocationLock(() => AssignWorkspaceCore(sessionId, workspace, workspaceRoot)) ?? AssignWorkspaceCore(sessionId, workspace, workspaceRoot);
            if (!assignment.Assigned) return false;
            boundRoot = assignment.RootPath;
        }

        if (boundRoot is not null)
            CleanupReplacedAutoWorkspace(sessionId, previousRoot, boundRoot);

        return true;
    }

    private (bool Assigned, string? RootPath) AssignWorkspaceCore(
        AgentSessionId sessionId,
        SessionWorkspaceAssociation workspace,
        string? workspaceRoot)
    {
        if (PersistenceEnabled)
        {
            var family = ResolveFamily(sessionId) ?? sessionId;
            var store = RequiredStore(family);
            if (store.FindSession(sessionId) is { WorkspaceId: { Length: > 0 } })
                return (false, null);

            var targetWorkspace = OpenAssignmentWorkspace(workspaceRoot, workspace.Label);
            if (!store.AssignWorkspace(sessionId, workspace.Id, workspace.Label, targetWorkspace?.RootPath))
                return (false, null);

            var root = targetWorkspace?.RootPath;
            if (root is not null && _workspaces is not null)
                _workspaces.RecordWorkspaceRootInMemory(sessionId, root);
            return (true, root);
        }

        lock (_gate)
        {
            if (_volatileWorkspaces.ContainsKey(sessionId)) return (false, null);
        }

        var volatileTarget = OpenAssignmentWorkspace(workspaceRoot, workspace.Label);
        lock (_gate)
        {
            if (_volatileWorkspaces.ContainsKey(sessionId)) return (false, null);
            _volatileWorkspaces[sessionId] = workspace;
        }

        var volatileRoot = volatileTarget?.RootPath;
        if (volatileRoot is not null && _workspaces is not null)
            _workspaces.RecordWorkspaceRootInMemory(sessionId, volatileRoot);
        return (true, volatileRoot);
    }

    private Workspace? OpenAssignmentWorkspace(string? workspaceRoot, string label) =>
        string.IsNullOrWhiteSpace(workspaceRoot) || _workspaces is null
            ? null
            : _workspaces.Registry.TryGetByPath(workspaceRoot)
              ?? _workspaces.Registry.OpenOrCreateAtPath(workspaceRoot, label);

    private void CleanupReplacedAutoWorkspace(
        AgentSessionId sessionId,
        string? previousRoot,
        string currentRoot)
    {
        if (_workspaces is null ||
            string.IsNullOrWhiteSpace(previousRoot) ||
            WorkspacePaths.Equals(previousRoot, currentRoot))
            return;

        try
        {
            _workspaces.TryDeleteUnreferencedEmptyManaged(previousRoot, sessionId);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Could not clean up replaced auto-allocated workspace '{WorkspaceRoot}'.",
                previousRoot);
        }
    }

    /// <summary>Forks a stored session: creates a new head in the source's root family database
    /// whose history is the source's first <paramref name="forkPointSeq" /> turns, and makes the
    /// fork the foreground session. The source session keeps its stored history; the fork starts
    /// empty above the fork point, so its next turn continues from there (ADR 0009 — existing
    /// turns are referenced, never copied).</summary>
    /// <returns>The new fork's session id.</returns>
    /// <param name="sourceId">The stored session to fork from.</param>
    /// <param name="forkPointSeq">How many of the source's committed turns the fork keeps;
    /// zero starts the fork from an empty history.</param>
    /// <param name="title">An explicit title; when omitted one is derived from the source's
    /// title or preview plus the branch point.</param>
    /// <exception cref="ArgumentException">Transcript persistence is disabled.</exception>
    /// <exception cref="AgentSessionNotFoundException">No family database holds the source.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The fork point is negative or beyond the source's committed turns.</exception>
    /// <param name="profileId">An optional model selection prepared before the fork is published.</param>
    public AgentSessionId Fork(AgentSessionId sourceId, int forkPointSeq, string? title = null, string? profileId = null)
    {
        if (!PersistenceEnabled)
        {
            throw new ArgumentException(
                "Transcript persistence is disabled; remove the --ephemeral opt-out (or Maieutics:Agent:Persistence:Enabled=false) to fork sessions.");
        }

        var familyId = ResolveFamily(sourceId) ?? throw new AgentSessionNotFoundException(sourceId);
        var store = RequiredStore(familyId);
        var forkId = AgentSessionId.Create();
        var effectiveTitle = title ?? ForkTitle(store, sourceId, forkPointSeq);
        var wrapper = CreateWrapper();
        if (profileId is not null)
        {
            var models = _modelProfiles ?? throw new ArgumentException("Model profiles are not available in this host.");
            wrapper?.SetOverride(models.PrepareProfileOverride(profileId));
        }
        var runtimeFork = AgentSession.Fork(
            ProviderFor(wrapper, forkId),
            store,
            sourceId,
            forkId,
            forkPointSeq,
            objectStore: _objectStore);
        var inherited = GetTitleState(sourceId);
        if (_workspaces?.TryGetWorkspaceRoot(sourceId) is { } sourceWorkspaceRoot)
            _workspaces.BindWorkspaceRoot(forkId, sourceWorkspaceRoot);
        IAgentSession forked = new TitledAgentSession(runtimeFork, this);
        store.CreateForkSession(forkId, sourceId, forkPointSeq, effectiveTitle,
            manualTitle: title is not null, titleMode: Titles.Mode(inherited));
        lock (_gate)
        {
            _sessionRegistry.RecordFamilyOwner(forkId, familyId);
            _live[forkId] = new LiveSession(forked, wrapper);
            _sessionRegistry.RegisterLive(forkId, runtimeFork);
            MoveForegroundLocked(forked);
        }

        _logger.LogDebug(
            "Forked session {SourceSessionId} to {SessionId} at turn {ForkPoint}.",
            sourceId,
            forkId,
            forkPointSeq);
        EnforceLiveCapacity(forkId);
        return forkId;
    }

    /// <summary>Sets the addressed session's model-profile override, so its next turn runs on
    /// that profile regardless of the process selection. The id resolves exactly like the
    /// process-level selection: a configured profile id, a model name matching exactly one
    /// configured profile, or an automatic <c>@source/model</c> selector (registered at resolve
    /// time, so it keeps resolving after the discovery cache expires). Clears the override when
    /// <paramref name="profileId" /> is <see langword="null" />. A stored-but-not-live session is
    /// lazily resumed first.</summary>
    /// <exception cref="ArgumentException">No runtime configuration is available or the
    /// profile is unknown.</exception>
    public void SetProfileOverride(AgentSessionId sessionId, string? profileId)
    {
        var wrapper = RequireWrapper(sessionId);
        var resolved = profileId is null ? null : _modelProfiles?.PrepareProfileOverride(profileId)
            ?? throw new ArgumentException("Model profiles are not available in this host.");
        lock (_gate)
        {
            if (wrapper.Override == resolved) return;
            wrapper.SetOverride(resolved);
            var changed = _profileChanged;
            _profileChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.TrySetResult();
        }
    }

    internal Task ObserveProfileChanges()
    {
        lock (_gate) return _profileChanged.Task;
    }

    /// <summary>Gets the addressed session's profile override, or
    /// <see langword="null" /> when it follows the process selection. A
    /// stored-but-not-live session is lazily resumed first.</summary>
    public string? GetProfileOverride(AgentSessionId sessionId)
    {
        return RequireWrapper(sessionId).Override;
    }

    /// <summary>Lists the stored sessions across all family databases, most recently active
    /// first. Sessions that never committed a turn have no row and are not listed, except
    /// sessions that were explicitly renamed: naming one creates a zero-turn row so the
    /// name survives.</summary>
    public IReadOnlyList<AgentSessionDescriptor> ListStoredSessions()
    {
        if (!PersistenceEnabled || FamiliesRoot is null || !Directory.Exists(FamiliesRoot)) return [];

        var descriptors = new List<AgentSessionDescriptor>();
        foreach (var directory in Directory.EnumerateDirectories(FamiliesRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var familyId)) continue;

            var family = new AgentSessionId(familyId);
            if (!File.Exists(SqliteTranscriptStore.FamilyDatabasePath(FamiliesRoot, family))) continue;
            var members = RequiredStore(family).ListSessions();
            lock (_gate)
            {
                foreach (var member in members)
                    if (member.Id != family) _sessionRegistry.RecordFamilyOwner(member.Id, family);
            }
            descriptors.AddRange(members);
        }

        if (_workspaces is not null)
        {
            for (var index = 0; index < descriptors.Count; index++)
            {
                var descriptor = descriptors[index];
                var canonical = _workspaces.Registry.CanonicalizeWorkspaceRoot(descriptor.WorkspaceRoot);
                if (!string.Equals(canonical, descriptor.WorkspaceRoot, StringComparison.Ordinal))
                {
                    descriptors[index] = new AgentSessionDescriptor(
                        descriptor.Id,
                        descriptor.CreatedAt,
                        descriptor.LastActivityAt,
                        descriptor.TurnCount,
                        descriptor.Title,
                        descriptor.Preview,
                        canonical,
                        descriptor.ParentSessionId,
                        descriptor.ForkPointSeq,
                        descriptor.Archived,
                        descriptor.Pinned,
                        descriptor.WorkspaceId,
                        descriptor.WorkspaceLabel);
                }
            }
        }

        return
        [
            .. descriptors
                .OrderByDescending(session => session.LastActivityAt),
        ];
    }

    /// <summary>Sets or clears a manual title. With persistence, an uncommitted session gets
    /// a zero-turn row; otherwise metadata lives with the live session. Whitespace-only
    /// titles release the lock and reset initial eligibility; manual titles are capped at 200 characters.</summary>
    /// <returns>The stored (normalized) title.</returns>
    /// <exception cref="ArgumentException">The title exceeds the length cap.</exception>
    public string? SetTitle(AgentSessionId sessionId, string? title)
    {
        string? normalized;
        if (string.IsNullOrWhiteSpace(title))
        {
            normalized = null;
        }
        else
        {
            normalized = title.Trim();
            if (normalized.Length > SqliteTranscriptStore.MaxDisplayTextLength)
            {
                throw new ArgumentException(
                    $"The session title must be at most {SqliteTranscriptStore.MaxDisplayTextLength} characters.");
            }
        }

        if (!PersistenceEnabled)
        {
            _ = Resolve(sessionId);
            lock (_gate)
            {
                var before = _volatileTitles.GetValueOrDefault(sessionId) ?? new SessionTitleState(null, false, 0);
                _volatileTitles[sessionId] = before with
                {
                    Title = normalized,
                    Manual = normalized is not null,
                    Revision = before.Revision + 1,
                    ControlRevision = before.ControlRevision + 1,
                    Initial = normalized is null ? "eligible" : "settled",
                    Source = normalized is null ? "preview" : "manual"
                };
            }
            Titles.Changed(sessionId);
            return normalized;
        }

        // A session with no family database yet is its own family root; naming it creates the
        // database and its zero-turn row.
        var familyId = ResolveFamily(sessionId) ?? sessionId;
        RequiredStore(familyId).SetTitle(sessionId, normalized);
        Titles.Changed(sessionId);
        return normalized;
    }

    /// <summary>Gets metadata for a live or stored session without changing its transcript.</summary>
    internal SessionTitleState GetTitleState(AgentSessionId sessionId)
    {
        if (PersistenceEnabled)
        {
            var family = ResolveFamily(sessionId);
            return family is { } id ? RequiredStore(id).GetTitleState(sessionId) : new SessionTitleState(null, false, 0);
        }
        lock (_gate) return _volatileTitles.GetValueOrDefault(sessionId) ?? new SessionTitleState(null, false, 0);
    }

    /// <summary>Reads a committed session projection without changing the foreground or
    /// resuming a stored session. Returns null when neither live nor stored state exists.</summary>
    internal SessionReadSnapshot? ReadSessionSnapshot(AgentSessionId sessionId)
    {
        IAgentSession? live = null;
        string? profileOverride = null;
        lock (_gate)
        {
            if (_live.TryGetValue(sessionId, out var entry))
            {
                live = entry.Session;
                profileOverride = entry.Profile?.Override;
            }
        }

        if (live is not null)
        {
            return new SessionReadSnapshot(
                sessionId,
                live.GetTranscriptSnapshot(),
                FindDescriptor(sessionId),
                GetTitleState(sessionId),
                profileOverride);
        }

        var descriptor = FindDescriptor(sessionId);
        var transcript = LoadStoredTranscript(sessionId);
        if (descriptor is null && transcript is null) return null;
        return new SessionReadSnapshot(
            sessionId, transcript, descriptor, GetTitleState(sessionId), profileOverride);
    }

    /// <summary>Atomically applies metadata without changing transcript state.</summary>
    internal bool TrySetTitleState(AgentSessionId id, SessionTitleState expected, SessionTitleState next)
    {
        bool changed;
        if (PersistenceEnabled)
        {
            var family = ResolveFamily(id) ?? id;
            var store = RequiredStore(family);
            changed = store.TrySetTitleState(id, expected, next);
        }
        else
        {
            lock (_gate)
            {
                var current = _volatileTitles.GetValueOrDefault(id) ?? new SessionTitleState(null, false, 0);
                changed = current == expected;
                if (changed) _volatileTitles[id] = next;
            }
        }
        if (changed) Titles.Changed(id);
        return changed;
    }

    internal void CompleteCheckpoint(AgentSessionId session, AgentRunId run) => _checkpoints?.CompleteRun(session, run);

    /// <summary>Gets the concrete runtime for the product's subagent composition.</summary>
    internal AgentSession? RuntimeSession(AgentSessionId id) => Resolve(id) switch
    {
        TitledAgentSession managed => managed.Inner as AgentSession,
        AgentSession raw => raw,
        _ => null
    };

    internal IDisposable ReserveMutation(AgentSessionId id)
    {
        var session = RuntimeSession(id) ??
                      throw new AgentSessionNotFoundException(id);
        lock (_gate)
        {
            if (!_live.TryGetValue(id, out var live) ||
                live.Session is not TitledAgentSession wrapper || !ReferenceEquals(wrapper.Inner, session))
                throw new AgentTurnInProgressException();
            return session.ReserveMutation();
        }
    }

    /// <summary>Acquires the addressed session's selected model for a metadata-only request.</summary>
    internal Task<IAgentRunProfileLease> AcquireTitleProfileAsync(AgentSessionId sessionId, CancellationToken cancellationToken)
    {
        _ = Resolve(sessionId);
        var selected = SelectTitleProfileProvider(sessionId);
        if ((_runProfileProvider ?? _profileProvider) is MaieuticsRunProfileProvider runtime)
            return runtime.AcquireTitleAsync((selected as MaieuticsSessionProfileProvider)?.Override, cancellationToken);
        return selected.AcquireAsync(cancellationToken);
    }

    internal bool IsKnownSession(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            if (_live.ContainsKey(sessionId)) return true;
        }
        if (!PersistenceEnabled)
            return false;
        try
        {
            return FindDescriptor(sessionId) is not null;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Acquires the current session-scoped run profile for a post-run action: includes
    /// workspace overlay plugins, hooks, tool approval, and the selected session profile.</summary>
    internal Task<IAgentRunProfileLease> AcquireSessionProfileAsync(
        AgentSessionId sessionId, CancellationToken cancellationToken)
    {
        _ = Resolve(sessionId);
        MaieuticsSessionProfileProvider? wrapper;
        lock (_gate)
        {
            wrapper = _live.TryGetValue(sessionId, out var entry)
                ? entry.Profile
                : null;
        }
        return ProviderFor(wrapper, sessionId).AcquireAsync(cancellationToken);
    }

    /// <summary>Selects the profile after resolution. The resolved entry may have been
    /// LRU-evicted before this gate is entered; eviction drops its override, so use the default.</summary>
    internal IAgentRunProfileProvider SelectTitleProfileProvider(AgentSessionId sessionId)
    {
        lock (_gate)
            return _live.TryGetValue(sessionId, out var entry)
                ? entry.Profile ?? _profileProvider
                : _profileProvider;
    }

    /// <summary>Finds one stored session's descriptor across family databases, or
    /// <see langword="null" /> when the session has no stored row.</summary>
    public AgentSessionDescriptor? FindDescriptor(AgentSessionId sessionId)
    {
        if (!PersistenceEnabled || FamiliesRoot is null || !Directory.Exists(FamiliesRoot)) return null;

        var familyId = ResolveFamily(sessionId);
        if (familyId is not { } resolved) return null;

        return RequiredStore(resolved).FindSession(sessionId);
    }

    /// <summary>Loads one stored session's committed transcript across family databases, or
    /// <see langword="null" /> when the session has no stored row. Fork heads load their
    /// ancestor prefix plus their own turns.</summary>
    public AgentTranscript? LoadStoredTranscript(AgentSessionId sessionId)
    {
        if (!PersistenceEnabled) return null;

        var familyId = ResolveFamily(sessionId);
        if (familyId is not { } resolved) return null;

        return RequiredStore(resolved).LoadTranscript(sessionId);
    }

    /// <summary>Reads one session's user-facing retention metadata. A session the store does not
    /// hold reads as neither archived nor pinned.</summary>
    internal SessionRetention GetSessionRetention(AgentSessionId sessionId)
    {
        if (PersistenceEnabled)
        {
            return FindDescriptor(sessionId) is { } descriptor
                ? new SessionRetention(descriptor.Archived, descriptor.Pinned)
                : default;
        }

        lock (_gate) return _volatileRetention.GetValueOrDefault(sessionId);
    }

    /// <summary>Sets or clears one session's archive and pin flags. Metadata-only: the
    /// transcript is untouched and an archived session stays resumable.</summary>
    /// <returns><see langword="false" /> when no stored or live session matches.</returns>
    internal bool SetSessionRetention(AgentSessionId sessionId, bool? archived = null, bool? pinned = null)
    {
        if (PersistenceEnabled)
        {
            var familyId = ResolveFamily(sessionId);
            return familyId is { } resolved &&
                   RequiredStore(resolved).SetSessionRetention(sessionId, archived, pinned);
        }

        lock (_gate)
        {
            if (!_live.ContainsKey(sessionId)) return false;
            var before = _volatileRetention.GetValueOrDefault(sessionId);
            _volatileRetention[sessionId] = new SessionRetention(
                archived ?? before.Archived,
                pinned ?? before.Pinned);
            return true;
        }
    }

    /// <summary>Deletes one session from the recovery surface. The stored row keeps its turns
    /// so forks that inherit from it stay readable; it no longer appears in listings and can no
    /// longer be addressed. Deleting the foreground session starts a fresh foreground.</summary>
    internal SessionDeleteOutcome DeleteSession(
        AgentSessionId sessionId,
        SessionWorkspaceAssociation? replacementWorkspace = null)
    {
        var key = sessionId;
        LiveSession? entry;
        lock (_gate) _live.TryGetValue(key, out entry);
        if (entry is not null && entry.Session.IsRunInProgress) return SessionDeleteOutcome.Busy;

        var stored = false;
        if (PersistenceEnabled && ResolveFamily(sessionId) is { } family)
        {
            var store = RequiredStore(family);
            if (store.ContainsSession(sessionId))
            {
                if (store.IsSessionDeleted(sessionId)) return SessionDeleteOutcome.NotFound;
                if (store.HasChildSessions(sessionId)) return SessionDeleteOutcome.HasChildren;
                if (!store.DeleteSession(sessionId)) return SessionDeleteOutcome.NotFound;
                stored = true;
            }
        }

        // A live session that never committed a turn has no stored row; removing the live
        // instance is the whole deletion for it.
        if (!stored && entry is null) return SessionDeleteOutcome.NotFound;

        bool wasForeground;
        lock (_gate)
        {
            if (entry is not null && entry.Session.IsRunInProgress) return SessionDeleteOutcome.Busy;
            wasForeground = entry is not null && ReferenceEquals(entry.Session, _foreground);
            if (entry is not null)
            {
                _live.Remove(key);
                _sessionRegistry.UnregisterLive(sessionId);
                _volatileTitles.Remove(sessionId);
                _volatileRetention.Remove(sessionId);
                _volatileWorkspaces.Remove(sessionId);
                PromptReports.Remove(sessionId);
            }
        }

        _sessionRegistry.ForgetWorkspaceRoot(sessionId);
        _sessionRegistry.RemoveFamilyOwner(sessionId);
        NotifyReleased(sessionId, deleted: true);
        if (wasForeground) StartNew(replacementWorkspace);
        _workspaces?.ForgetSession(sessionId);
        _plans?.Forget(sessionId);
        _logger.LogInformation("Deleted session {SessionId}.", sessionId.Value.ToString("N"));
        return SessionDeleteOutcome.Deleted;
    }

    internal (int KeepCount, AgentAuthoredInput? Input)? FindCommittedTurn(AgentSessionId sessionId, AgentRunId runId) =>
        PersistenceEnabled && ResolveFamily(sessionId) is { } family
            ? RequiredStore(family).FindCommittedTurn(sessionId, runId)
            : null;

    /// <summary>Reads the persisted usage of every turn visible in one session's fork lineage,
    /// or an empty list when this host persists no usage.</summary>
    internal IReadOnlyList<StoredTurnUsage> ReadSessionTurnUsages(AgentSessionId sessionId) =>
        PersistenceEnabled && ResolveFamily(sessionId) is { } family
            ? RequiredStore(family).ReadSessionTurnUsages(sessionId)
            : [];

    internal IReadOnlyList<AgentSessionDescriptor> ListFamily(AgentSessionId id) =>
        PersistenceEnabled && ResolveFamily(id) is { } family ? RequiredStore(family).ListSessions() : [];

    internal Dictionary<AgentRunId, int> FindCommittedTurnBoundaries(
        AgentSessionId sessionId, IReadOnlyCollection<AgentRunId> runIds) =>
        PersistenceEnabled && runIds.Count > 0 && ResolveFamily(sessionId) is { } family
            ? RequiredStore(family).FindCommittedTurnBoundaries(sessionId, runIds)
            : [];

    internal IReadOnlyList<AgentChildRunReport> ReadChildReports(
        AgentSessionId id, AgentRunId? childRunId, int maximumCount) =>
        _sessionRegistry.ReadChildReports(id, childRunId, maximumCount);

    internal (long Count, System.Collections.Immutable.ImmutableArray<AgentTranscriptTurn> Turns)? ReadStoredHistory(
        AgentSessionId sessionId, long offset, int count, long? capturedCount) =>
        PersistenceEnabled && ResolveFamily(sessionId) is { } family
            ? RequiredStore(family).ReadHistory(sessionId, offset, count, capturedCount)
            : null;

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await Titles.DisposeAsync().ConfigureAwait(false);
        if (_ownsSessionRegistry)
            _sessionRegistry.Dispose();
    }

    /// <summary>Asynchronously ingests bytes into the content-addressed object store (the
    /// attachment upload path). Identical bytes deduplicate by address. Null when this host has
    /// no object store (Agent persistence disabled), which the frontend surfaces as a typed
    /// failure.</summary>
    public async Task<AgentObjectDescriptor?> IngestObjectAsync(
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_objectStore is ObjectStore store)
        {
            var ingested = await store.IngestAsync(content, cancellationToken).ConfigureAwait(false);
            return new AgentObjectDescriptor(ingested.Sha256, ingested.Size);
        }

        if (_objectStore is null) return null;
        using var buffered = new MemoryStream();
        await content.CopyToAsync(buffered, cancellationToken).ConfigureAwait(false);
        buffered.Position = 0;
        return _objectStore.Ingest(buffered);
    }

    /// <summary>Describes a published object without opening it; null when the store is absent
    /// or the address is not present. The turn build path resolves attachment markers against
    /// this so a pruned or never-ingested address fails typed instead of entering a run.</summary>
    public AgentObjectDescriptor? DescribeObject(string sha256)
    {
        return _objectStore is ObjectStore store ? store.Describe(sha256) : null;
    }

    /// <summary>Maintenance pass: deletes stored objects that no committed turn references and
    /// that were last written before the grace cutoff. Returns the number removed.</summary>
    /// <exception cref="ArgumentException">Transcript persistence is disabled.</exception>
    public int PruneObjects(TimeSpan gracePeriod)
    {
        if (_reclaimer is null || !PersistenceEnabled)
            throw new ArgumentException(
                "Transcript persistence is disabled; remove the --ephemeral opt-out (or Maieutics:Agent:Persistence:Enabled=false) to reclaim objects.");

        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        if (FamiliesRoot is not null && Directory.Exists(FamiliesRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(FamiliesRoot))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var familyId)) continue;

                liveIds.UnionWith(RequiredStore(new AgentSessionId(familyId)).GetReferencedObjectIds());
            }
        }
        if (_checkpoints is not null) liveIds.UnionWith(_checkpoints.GetReferencedObjectIds());

        return _reclaimer.DeleteExcept(liveIds, DateTimeOffset.UtcNow - gracePeriod);
    }

    /// <summary>Maintenance pass: rebuilds the derived inspection view (one relative link per
    /// referenced object per session) from the canonical databases. Best effort — platforms
    /// without symlink support simply keep an empty view. Returns the number of live links.</summary>
    /// <exception cref="ArgumentException">Transcript persistence is disabled.</exception>
    public int RepairObjectView()
    {
        if (!PersistenceEnabled || FamiliesRoot is null || _viewSessionsRoot is null || _objectsRoot is null)
            throw new ArgumentException(
                "Transcript persistence is disabled; remove the --ephemeral opt-out (or Maieutics:Agent:Persistence:Enabled=false) to build the object view.");

        var familyStores = new List<SqliteTranscriptStore>();
        if (Directory.Exists(FamiliesRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(FamiliesRoot))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var familyId)) continue;

                familyStores.Add(RequiredStore(new AgentSessionId(familyId)));
            }
        }

        return AgentObjectView.Repair(_viewSessionsRoot, _objectsRoot, familyStores);
    }

    /// <summary>Derives the fork's display title: the source's title or preview, collapsed to
    /// one line and capped, plus the branch point. A source with neither stays untitled.</summary>
    private static string? ForkTitle(
        SqliteTranscriptStore store,
        AgentSessionId sourceId,
        int forkPointSeq)
    {
        var source = store.FindSession(sourceId);
        var display = source?.Title ?? source?.Preview;
        if (string.IsNullOrWhiteSpace(display)) return null;

        var oneLine = string.Join(' ', display.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var suffix = $" · branch @ turn {forkPointSeq + 1}";
        var budget = SqliteTranscriptStore.MaxDisplayTextLength - suffix.Length;
        var body = oneLine.Length <= budget ? oneLine : oneLine[..budget] + "…";
        return body + suffix;
    }

    /// <summary>Reads the foreground session's identity and turn count atomically so the
    /// compatibility alias cannot mix two foregrounds.</summary>
    public (AgentSessionId Id, long Turns) ForegroundInfo
    {
        get
        {
            lock (_gate)
            {
                return (_foreground.Id, _foreground.GetContextUsage(null).RetainedTurns);
            }
        }
    }

    private IAgentSession Foreground
    {
        get
        {
            lock (_gate)
            {
                return _foreground;
            }
        }
    }

    private void MoveForeground(IAgentSession session)
    {
        lock (_gate)
        {
            MoveForegroundLocked(session);
        }
    }

    private void MoveForegroundLocked(IAgentSession session)
    {
        _foreground = session;
    }

    /// <summary>Creates the per-session profile wrapper, or returns
    /// <see langword="null" /> when no runtime configuration backs per-session overrides.</summary>
    private MaieuticsSessionProfileProvider? CreateWrapper()
    {
        return _runProfileProvider is null ? null : new MaieuticsSessionProfileProvider(_runProfileProvider);
    }

    internal bool ChangeHumanRequests(AgentSessionId sessionId, bool? enabled) =>
        ChangeInteraction(sessionId, enabled, null).HumanRequests;

    internal (bool HumanRequests, bool ImageOutput) ChangeInteraction(
        AgentSessionId sessionId, bool? humanRequests, bool? imageOutput)
    {
        lock (_gate)
        {
            if (!_live.TryGetValue(sessionId, out var entry))
                throw new AgentSessionNotFoundException(sessionId);
            entry.HumanRequests = humanRequests;
            if (imageOutput is { } enabled) entry.ImageOutput = enabled;
            return (humanRequests ?? _interactionTools?.HumanRequests ?? false, entry.ImageOutput);
        }
    }

    internal (bool HumanRequests, bool ImageOutput) InteractionFor(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            _live.TryGetValue(sessionId, out var entry);
            return (entry?.HumanRequests ?? _interactionTools?.HumanRequests ?? false, entry?.ImageOutput ?? false);
        }
    }

    private IAgentRunProfileProvider ProviderFor(MaieuticsSessionProfileProvider? wrapper, AgentSessionId sessionId)
    {
        var inner = wrapper ?? _profileProvider;
        Func<string?> workspaceRoot = () => _workspaces?.Resolve(sessionId).RootPath;
        var composed = new InteractionProfileProvider(inner, _subagents, _interactionTools, _promptOrchestrator,
            _compactionPromptOrchestrator, _systemPrompts, workspaceRoot, () => InteractionFor(sessionId),
            _objectStore is not null, BuildPromptHostState);
        return new TitleProfileProvider(composed, Titles, sessionId);
    }

    private IReadOnlyDictionary<string, object?> BuildPromptHostState(AgentSessionId sessionId)
    {
        var state = GetTitleState(sessionId);
        return new Dictionary<string, object?>
        {
            [PromptHostStateKeys.SessionTitle] = new PromptSessionTitleState(state.Title, state.Manual,
                Titles.Mode(state))
        };
    }

    /// <summary>Captures the product's subagent and interaction tool settings alongside the
    /// selected model, tools, and limits.</summary>
    private sealed class InteractionProfileProvider(
        IAgentRunProfileProvider inner,
        AgentSubagentOptions? subagents,
        AgentInteractionTools? interactionTools,
        PromptOrchestrator promptOrchestrator,
        CompactionPromptOrchestrator compactionPromptOrchestrator,
        ISystemPromptSource? systemPrompts,
        Func<string?>? workspaceRootAccessor,
        Func<(bool HumanRequests, bool ImageOutput)> interaction,
        bool documents,
        Func<AgentSessionId, IReadOnlyDictionary<string, object?>> hostStateAccessor) : IAgentRunProfileProvider
    {
        public async Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default)
        {
            var settings = interaction();
            var availableInteractionTools = interactionTools is null
                ? null : interactionTools with { HumanRequests = settings.HumanRequests };
            var resolvedWorkspaceRoot = workspaceRootAccessor?.Invoke();
            var lease = (inner is IWorkspaceScopedRunProfileProvider scoped
                            ? await scoped.AcquireAsync(resolvedWorkspaceRoot, cancellationToken).ConfigureAwait(false)
                            : await inner.AcquireAsync(cancellationToken).ConfigureAwait(false))
                        ?? throw new InvalidOperationException("The Agent run profile provider returned a null lease.");
            var profile = lease.Profile;
            var innerOptions = profile.Options;
            var adjusted = new AgentRunProfile(
                profile.ChatClient,
                innerOptions with
                {
                    Subagents = subagents ?? profile.Options.Subagents,
                    InteractionTools = availableInteractionTools ?? profile.Options.InteractionTools,
                    OutputTarget = AgentOutputTarget.Human(settings.ImageOutput, documents),
                    ComposeCompactionInstructions = innerOptions.ComposeCompactionInstructions ??
                        (async (request, ct) =>
                        {
                            var context = new CompactionPromptContext(
                                workspaceRootAccessor?.Invoke(),
                                request.Trigger,
                                request.TurnCount,
                                request.CutoffTurns,
                                request.RetainedTurns,
                                request.MaxSummaryCharacters);
                            return await compactionPromptOrchestrator.ComposeAsync(context, null, ct)
                                .ConfigureAwait(false);
                        }),
                    ComposeInstructions = innerOptions.ComposeInstructions ?? (async (request, ct) =>
                    {
                        var currentWorkspaceRoot = workspaceRootAccessor?.Invoke();
                        var context = PromptComposeContext.Create(
                            request,
                            currentWorkspaceRoot,
                            systemPrompts?.ActiveExtensionPoints(currentWorkspaceRoot).ToHashSet(StringComparer.Ordinal),
                            hostStateAccessor(request.SessionId));
                        var result = await promptOrchestrator.ComposeAsync(
                            context,
                            innerOptions.SystemPrompt,
                            innerOptions.MaxInstructionCharacters,
                            ct).ConfigureAwait(false);
                        return result.Sections;
                    })
                },
                profile.ModelIdentity,
                profile.Capabilities,
                profile.HostedCapabilities,
                profile.Tools,
                profile.HostedTools, profile.ContextWindow);
            return new Lease(lease, adjusted);
        }

        private sealed class Lease(IAgentRunProfileLease inner, AgentRunProfile profile) : IAgentRunProfileLease
        {
            public AgentRunProfile Profile { get; } = profile;

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    /// <summary>Creates and registers a fresh live session (its own family database), making
    /// it the foreground. Used for the boot session.</summary>
    private IAgentSession CreateLive(AgentSessionId sessionId)
    {
        var wrapper = CreateWrapper();
        var runtimeSession = new AgentSession(
            ProviderFor(wrapper, sessionId),
            transcriptStore: OpenStore(sessionId),
            objectStore: _objectStore,
            sessionId: sessionId);
        IAgentSession session = new TitledAgentSession(runtimeSession, this);
        lock (_gate)
        {
            _live[sessionId] = new LiveSession(session, wrapper);
            _sessionRegistry.RegisterLive(sessionId, runtimeSession);
            MoveForegroundLocked(session);
        }

        return session;
    }

    /// <summary>Requires the addressed session's profile wrapper, lazily resuming a stored
    /// session so addressed <c>%model</c> commands work on a freshly reopened notebook.</summary>
    private MaieuticsSessionProfileProvider RequireWrapper(AgentSessionId sessionId)
    {
        if (_runProfileProvider is null)
        {
            throw new ArgumentException("Model profile selection is not available in this host.");
        }

        Resolve(sessionId);

        lock (_gate)
        {
            if (_live.TryGetValue(sessionId, out var entry) && entry.Profile is { } profile)
            {
                return profile;
            }
        }

        throw new ArgumentException("The session's profile provider is not configured.");
    }

    /// <summary>Acquires a cooperative eviction-pin lease on a live session. A pinned
    /// session is skipped by <see cref="EnforceLiveCapacity" /> (both at candidacy and at
    /// the removal re-check), so a session with active queued turn work (ADR 0025) is not
    /// evicted while it is active interest. Eviction stays survivable through lazy-resume,
    /// so the lease is capacity management, not a lifetime guarantee. Returns
    /// <see langword="null" /> for an unknown session id. Disposing the lease releases the
    /// pin exactly once, harmlessly, even after an eviction or disposal.</summary>
    internal IDisposable? TryPinSession(AgentSessionId sessionId)
    {
        var key = sessionId;
        lock (_gate)
        {
            if (!_live.TryGetValue(key, out var entry)) return null;

            entry.AddPin();
        }

        _logger.LogDebug("Pinned session {SessionId} against eviction.", sessionId);
        return new SessionPin(this, key);
    }

    /// <summary>Whether a live session currently holds at least one eviction-pin lease,
    /// so tests and diagnostics can observe pin lifetime across queue drain and
    /// disposal. An unknown or unpinned session is not pinned.</summary>
    internal bool IsPinned(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            return _live.TryGetValue(sessionId, out var entry) && entry.IsPinned;
        }
    }

    internal event Action<AgentSessionId, bool>? SessionReleased;

    private void NotifyReleased(AgentSessionId id, bool deleted)
    {
        if (SessionReleased is not { } listeners) return;
        foreach (Action<AgentSessionId, bool> listener in listeners.GetInvocationList())
        {
            try { listener(id, deleted); }
            catch (Exception error)
            {
                _logger.LogWarning("Session cleanup failed for {SessionId} ({ErrorType}).", id, error.GetType().Name);
            }
        }
    }

    private void ReleasePin(AgentSessionId key)
    {
        lock (_gate)
        {
            if (_live.TryGetValue(key, out var entry)) entry.RemovePin();

            // An evicted or replaced entry has no pin left to release; the lease is
            // cooperative and never resurrects a session.
        }

        _logger.LogDebug("Released the eviction pin for session {SessionId}.", key);
    }

    /// <summary>Keeps the live set bounded, evicting the least recently used sessions that
    /// can still be lazily re-resumed from storage. Eviction drops the session's profile
    /// override with it (overrides are not durable; a re-resume follows the process
    /// selection). A session with a run in flight is never
    /// evicted (evicting it would let the next addressed turn build a second instance for
    /// the same identity and break the per-instance single-run gate), a pinned session is
    /// skipped (see <see cref="TryPinSession" />), the newly activated
    /// session is protected, and a candidate that was touched after candidacy is skipped.
    /// Runs outside the gate because resumability checks open family databases.</summary>
    private void EnforceLiveCapacity(AgentSessionId? protectedId = null)
    {
        List<(long Touched, AgentSessionId Id)> candidates;
        List<(AgentSessionId Id, string Reason)> skipped;
        lock (_gate)
        {
            if (_live.Count <= LiveSessionCapacity) return;

            candidates = [];
            skipped = [];
            foreach (var entry in _live.Values)
            {
                var skipReason =
                    ReferenceEquals(entry.Session, _foreground) ? "foreground" :
                    entry.Session.IsRunInProgress ? "run-in-flight" :
                    entry.IsPinned ? "pinned" :
                    protectedId is not null && entry.Session.Id == protectedId.Value ? "protected" :
                    null;
                if (skipReason is { } reason)
                {
                    skipped.Add((entry.Session.Id, reason));
                }
                else
                {
                    candidates.Add((entry.Touched, entry.Session.Id));
                }
            }

            // OrderBy is stable like the LINQ pipeline this replaces; List<T>.Sort is not,
            // and eviction order must not reshuffle when Touched ticks tie.
            candidates = [.. candidates.OrderBy(entry => entry.Touched)];
        }

        foreach (var (id, reason) in skipped)
        {
            _logger.LogDebug("Eviction skipped session {SessionId}: {Reason}.", id, reason);
        }

        foreach (var (touched, id) in candidates)
        {
            var family = ResolveFamily(id);
            if (family is null || !RequiredStore(family.Value).ContainsSession(id)) continue;

            var evicted = false;
            string? recheckSkipReason = null;
            lock (_gate)
            {
                if (_live.Count <= LiveSessionCapacity) return;
                // Still the stale entry we evaluated: not foreground or protected,
                // not pinned, not touched since candidacy, and with no run in flight.
                if (_live.TryGetValue(id, out var entry) &&
                    entry.Touched == touched &&
                    !ReferenceEquals(entry.Session, _foreground) &&
                    !entry.Session.IsRunInProgress &&
                    !entry.IsPinned &&
                    (protectedId is null || entry.Session.Id != protectedId.Value))
                {
                    _live.Remove(id);
                    _sessionRegistry.UnregisterLive(id);
                    evicted = true;
                }
                else if (_live.TryGetValue(id, out var current))
                {
                    recheckSkipReason =
                        current.Touched != touched ? "touched-since-candidacy" :
                        ReferenceEquals(current.Session, _foreground) ? "foreground" :
                        current.Session.IsRunInProgress ? "run-in-flight" :
                        current.IsPinned ? "pinned" :
                        "protected";
                }
            }

            if (evicted)
            {
                NotifyReleased(id, deleted: false);
                PromptReports.Remove(id);
                _logger.LogInformation(
                    "Evicted session {SessionId} from the live set (last touched at {TouchedAt}).",
                    id,
                    touched);
            }
            else if (recheckSkipReason is { } reason)
            {
                _logger.LogDebug("Eviction skipped session {SessionId}: {Reason}.", id, reason);
            }
        }
    }

    private SqliteTranscriptStore? OpenStore(AgentSessionId familyId) => _sessionRegistry.OpenStore(familyId);

    private SqliteTranscriptStore RequiredStore(AgentSessionId familyId) => _sessionRegistry.RequiredStore(familyId);

    private AgentSessionId? ResolveFamily(AgentSessionId sessionId) => _sessionRegistry.ResolveFamily(sessionId);

    private sealed class LiveSession(IAgentSession session, MaieuticsSessionProfileProvider? profile)
    {
        private int _pins;

        public IAgentSession Session { get; } = session;

        public MaieuticsSessionProfileProvider? Profile { get; } = profile;
        public bool? HumanRequests { get; set; }
        public bool ImageOutput { get; set; }

        public long Touched { get; private set; } = Environment.TickCount64;

        /// <summary>Whether an eviction-pin lease is held. Read and written under the
        /// manager gate.</summary>
        public bool IsPinned => _pins > 0;

        public void Touch()
        {
            Touched = Environment.TickCount64;
        }

        public void AddPin()
        {
            _pins++;
        }

        public void RemovePin()
        {
            _pins--;
        }
    }

    /// <summary>One eviction-pin lease; disposal releases the pin exactly once.</summary>
    private sealed class SessionPin(MaieuticsAgentSessionManager owner, AgentSessionId key) : IDisposable
    {
        private int _disposeState;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

            owner.ReleasePin(key);
        }
    }
}
