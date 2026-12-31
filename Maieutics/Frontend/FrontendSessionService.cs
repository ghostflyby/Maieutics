using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Plugins;
using Maieutics.Providers.Probing;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>Typed failure carried to the HTTP surface as a protocol error body.</summary>
internal sealed class FrontendFailureException(string code, string message, FrontendRenderDiagnostic[]? diagnostics = null) : Exception(message)
{
    /// <summary>Gets the stable protocol error code.</summary>
    public string Code { get; } = code;

    /// <summary>Gets optional bounded rendering diagnostics.</summary>
    public FrontendRenderDiagnostic[]? Diagnostics { get; } = diagnostics;
}

/// <summary>
///     Orchestrates the frontend protocol against the executable's single authoritative
///     agent session: turn submission (one in-flight run per session; concurrent direct
///     turns are typed busy errors — server-side turn queuing lives in
///     <see cref="FrontendTurnQueue" /> on top of the same gate, ADR 0025), cancel,
///     transcript snapshots, session lifecycle, and run-stream lookup for the events
///     WebSocket. Runs are owned by their <see cref="FrontendRunStream" />, which keeps
///     events flowing and replayable regardless of connections.
/// </summary>
internal sealed class FrontendSessionService : IFrontendSessionFramePublisher
{
    private readonly MaieuticsCommandExecutor _commandExecutor;
    private readonly FrontendDenoReplPresentationRouter _presentationRouter;
    private readonly FrontendRunRegistry _registry = new();
    private readonly MaieuticsAgentSessionManager _sessionManager;
    private readonly MaieuticsStatusProvider? _statusProvider;
    private readonly IMaieuticsRuntimeConfiguration? _runtimeConfiguration;
    private readonly IMaieuticsModelProfileController? _modelProfiles;
    private readonly MaieuticsConfigurationReloader? _reloader;
    private readonly SessionWorkspaceRouter? _workspaces;
    private readonly SubagentEventBuffer? _subagentEvents;
    private readonly Func<AgentSessionId?, SkillCatalog?> _skillCatalogResolver;
    private readonly Func<string?, IReadOnlyList<McpPromptServerAccess>>? _promptServersAccessor;
    private readonly MemoryStore? _memory;
    private readonly AgentPlanStore? _plans;
    private readonly ILogger _logger;
    private readonly FrontendRunStreams _runStreams;
    // Admissions are serialized per striped shard: the session's single-run gate is claimed
    // inside StartTurnAsync, but a guarded admission must observe the same transcript the run
    // will append to. The stripes bound the gate count without a per-session dictionary.
    private readonly SemaphoreSlim[] _admissionStripes = Enumerable
        .Range(0, 32)
        .Select(static _ => new SemaphoreSlim(1, 1))
        .ToArray();
    private readonly Lock _viewsGate = new();
    private readonly Dictionary<string, FrontendConversationView> _views = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _viewlessAdmissions = new(StringComparer.Ordinal);
    internal FrontendCommittedHistory History { get; }

    /// <summary>Acquires one bounded executable-owned view projection. A reservation prevents eviction during an HTTP operation.</summary>
    internal ConversationReservation OpenConversation(string sessionId)
    {
        return OpenConversation(ResolveSession(sessionId));
    }

    private ConversationReservation OpenConversation(IAgentSession session)
    {
        var sessionId = session.Id.ToString();
        while (true)
        {
            FrontendRunStream? before;
            lock (_viewsGate)
            {
                if (_views.TryGetValue(sessionId, out var existing)) return Reserve(existing);
                before = CheckViewCanOpen(sessionId);
            }

            var pending = before is { HasPendingView: true } ? before : null;
            var snapshot = session.GetTranscriptSnapshot();
            // Commit can precede the pump's terminal pair. Replay owns that turn until the fence.
            if (pending is not null && snapshot.Turns.Length > 0 && snapshot.Turns[^1].RunId == pending.RunId)
                snapshot = new AgentTranscript(session.Id, snapshot.Version, snapshot.Turns.RemoveAt(snapshot.Turns.Length - 1));
            var boundaries = _sessionManager.FindCommittedTurnBoundaries(
                session.Id, snapshot.Turns.Select(static turn => turn.RunId).ToArray());
            var targets = new Dictionary<string, FrontendBranchTarget>(boundaries.Count, StringComparer.Ordinal);
            var branchIndex = BuildBranchIndex(session.Id);
            foreach (var turn in snapshot.Turns)
            {
                if (boundaries.TryGetValue(turn.RunId, out var keepCount))
                {
                    var runId = turn.RunId.ToString();
                    var last = snapshot.Turns[^1].RunId;
                    targets.TryAdd(runId, new FrontendBranchTarget(runId, keepCount,
                        turn.AuthoredInput is not null,
                        Truncated: turn.Truncated && turn.RunId == last,
                        CanContinue: turn.Truncated && turn.RunId == last,
                        Navigation: branchIndex?.NavigationFor(session.Id, keepCount)));
                }
            }
            var workspaceRoot = TryResolveSessionWorkspaceRoot(sessionId);
            var plugins = _commandExecutor.Plugins;
            var candidate = new FrontendConversationView(sessionId,
                plugins is null
                    ? null
                    : (pluginId, presenter) =>
                        plugins.IsActiveComponentPresenter(pluginId, presenter, workspaceRoot),
                plugins is null ? null : () => plugins.GenerationEpoch);
            candidate.Seed(FrontendTranscriptMapper.ToTranscript(snapshot), targets);

            lock (_viewsGate)
            {
                if (_views.TryGetValue(sessionId, out var existing)) return Reserve(existing);
                if (!ReferenceEquals(before, CheckViewCanOpen(sessionId))) continue;
                string? victimKey = null;
                if (_views.Count >= 16)
                {
                    var victim = _views.FirstOrDefault(pair => pair.Value.CanEvict);
                    if (victim.Value is null)
                        throw new FrontendFailureException("view_capacity", "All sixteen view projections are in use.");
                    victimKey = victim.Key;
                }
                if (pending is not null && !pending.TryAttachView(candidate)) continue;
                if (victimKey is not null) _views.Remove(victimKey);
                _views.Add(sessionId, candidate);
                return Reserve(candidate);
            }
        }
    }

    // Called under _viewsGate before seeding and again before publishing.
    private FrontendRunStream? CheckViewCanOpen(string sessionId)
    {
        var latest = _runStreams.LatestFor(sessionId);
        if (_viewlessAdmissions.ContainsKey(sessionId))
            throw new FrontendFailureException("view_unavailable", "Turn admission is in progress. Retry opening the conversation.");
        if (latest is not null && !latest.Settled.IsCompleted && !latest.HasPendingView)
            throw new FrontendFailureException("view_unavailable", "The active run cannot attach a late view. Reopen after settlement.");
        if (_views.Count >= 16 && !_views.Values.Any(static view => view.CanEvict))
            throw new FrontendFailureException("view_capacity", "All sixteen view projections are in use.");
        return latest;
    }

    private static ConversationReservation Reserve(FrontendConversationView view)
    {
        view.Reserve();
        return new ConversationReservation(view);
    }

    internal sealed class ConversationReservation(FrontendConversationView view) : IDisposable
    {
        private int _disposed;
        internal FrontendConversationView View { get; } = view;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) View.Release();
        }
    }

    public FrontendSessionService(
        MaieuticsAgentSessionManager sessionManager,
        MaieuticsCommandExecutor commandExecutor,
        FrontendDenoReplPresentationRouter presentationRouter,
        ILogger<FrontendSessionService> logger,
        ISearchTextProjector searchTextProjector,
        IMaieuticsRuntimeConfiguration runtimeConfiguration,
        IMaieuticsModelProfileController modelProfiles,
        MaieuticsConfigurationReloader reloader,
        MaieuticsStatusProvider statusProvider,
        SessionWorkspaceRouter workspaces,
        SubagentEventBuffer subagentEvents,
        IMcpPromptServerSource promptServers,
        MemoryStore memory,
        AgentPlanStore plans,
        FrontendRunStreams runStreams)
        : this(
            sessionManager,
            commandExecutor,
            presentationRouter,
            logger,
            searchTextProjector,
            runtimeConfiguration,
            statusProvider,
            subagentEvents,
            workspaces.ResolveSkillCatalog,
            promptServers.GetPromptServers,
            memory,
            plans,
            runStreams,
            modelProfiles,
            reloader)
    {
        _workspaces = workspaces;
    }

    internal FrontendSessionService(
        MaieuticsAgentSessionManager sessionManager,
        MaieuticsCommandExecutor commandExecutor,
        FrontendDenoReplPresentationRouter presentationRouter,
        ILogger<FrontendSessionService> logger,
        ISearchTextProjector searchTextProjector,
        IMaieuticsRuntimeConfiguration? runtimeConfiguration = null,
        MaieuticsStatusProvider? statusProvider = null,
        SubagentEventBuffer? subagentEvents = null,
        SkillCatalog? skillCatalog = null,
        Func<string?, IReadOnlyList<McpPromptServerAccess>>? promptServersByWorkspace = null,
        MemoryStore? memory = null,
        AgentPlanStore? plans = null,
        FrontendRunStreams? runStreams = null,
        IMaieuticsModelProfileController? modelProfiles = null,
        MaieuticsConfigurationReloader? reloader = null)
        : this(
            sessionManager,
            commandExecutor,
            presentationRouter,
            logger,
            searchTextProjector,
            runtimeConfiguration,
            statusProvider,
            subagentEvents,
            _ => skillCatalog,
            promptServersByWorkspace,
            memory,
            plans,
            runStreams,
            modelProfiles,
            reloader)
    {
    }

    private FrontendSessionService(
        MaieuticsAgentSessionManager sessionManager,
        MaieuticsCommandExecutor commandExecutor,
        FrontendDenoReplPresentationRouter presentationRouter,
        ILogger<FrontendSessionService> logger,
        ISearchTextProjector searchTextProjector,
        IMaieuticsRuntimeConfiguration? runtimeConfiguration,
        MaieuticsStatusProvider? statusProvider,
        SubagentEventBuffer? subagentEvents,
        Func<AgentSessionId?, SkillCatalog?> skillCatalogResolver,
        Func<string?, IReadOnlyList<McpPromptServerAccess>>? promptServersByWorkspace,
        MemoryStore? memory,
        AgentPlanStore? plans,
        FrontendRunStreams? runStreams,
        IMaieuticsModelProfileController? modelProfiles,
        MaieuticsConfigurationReloader? reloader)
    {
        History = new FrontendCommittedHistory(sessionManager, searchTextProjector);
        _sessionManager = sessionManager;
        _commandExecutor = commandExecutor;
        _presentationRouter = presentationRouter;
        _logger = logger;
        _runtimeConfiguration = runtimeConfiguration;
        _modelProfiles = modelProfiles;
        _reloader = reloader;
        _statusProvider = statusProvider;
        _subagentEvents = subagentEvents;
        _skillCatalogResolver = skillCatalogResolver;
        _promptServersAccessor = promptServersByWorkspace;
        _memory = memory;
        _plans = plans;
        _runStreams = runStreams ?? new FrontendRunStreams();
    }

    /// <summary>Whether this host exposes the session plan tool and its header projection.</summary>
    internal bool HasPlan => _plans is not null;

    /// <summary>Projects one session's checklist for the wire, or null when it never planned.</summary>
    internal FrontendPlanState? DescribePlan(string sessionId) =>
        ToPlan(_plans?.Get(ResolveSession(sessionId).Id));

    /// <summary>Waits until the addressed session's plan revision is newer than the caller's.</summary>
    internal Task WaitForPlanChangeAsync(string sessionId, long revision, CancellationToken cancellationToken) =>
        _plans is { } plans
            ? plans.WaitForChangeAsync(ResolveSession(sessionId).Id, revision, cancellationToken)
            : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    private static FrontendPlanState? ToPlan(AgentPlanState? plan) => plan is null
        ? null
        : new FrontendPlanState(
            plan.Revision,
            plan.Explanation,
            [.. plan.Steps.Select(static step => new FrontendPlanStep(step.Step, step.Status))]);

    /// <summary>Executes a Maieutics command cell and returns its markdown answer plus
    /// whether this execution moved the foreground session. The addressing session scopes
    /// session-aware commands (%session current, %model use); a null context keeps the
    /// foreground semantics of the session-blind command endpoint.</summary>
    public async Task<(string Markdown, bool MovedForeground)> ExecuteCommandAsync(
        string text,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        var answer = await _commandExecutor.ExecuteAsync(text, session, cancellationToken).ConfigureAwait(false);
        return (answer.Markdown, answer.MovedForeground);
    }

    /// <summary>Renders the status snapshot as markdown after ensuring the addressed workspace's
    /// plugin overlay host is ready.</summary>
    /// <exception cref="FrontendFailureException">The status provider is unavailable.</exception>
    public async Task<string> CaptureStatusMarkdownAsync(
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (_statusProvider is null)
            throw new FrontendFailureException(
                FrontendErrors.CommandError, "Status is not available in this host.");

        AgentSessionId? addressed = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
            addressed = ResolveSession(sessionId).Id;
        var snapshot = await _statusProvider.CaptureAsync(addressed, cancellationToken).ConfigureAwait(false);
        return MaieuticsStatusRenderer.Render(snapshot);
    }

    internal bool IsCommand(string text, AgentSessionId? sessionId = null) => _commandExecutor.IsCommand(text, sessionId);

    internal async Task<FrontendCompleteResponse> CompleteAsync(FrontendCompleteRequest request, CancellationToken token)
    {
        if (_commandExecutor.Plugins is not { } plugins) return Complete(request);
        var baseline = Complete(request);
        var workspaceRoot = AgentSessionId.TryParse(request.SessionId, out var completeSessionId)
            ? _workspaces?.TryResolve(completeSessionId)?.RootPath
            : null;
        var scopedPlugins = plugins.ForWorkspace(workspaceRoot);
        var before = request.Text[..request.Cursor].TrimStart();
        if (before.StartsWith('@') && !before.Any(char.IsWhiteSpace))
        {
            var parts = before[1..].Split('/', 2);
            var providers = await scopedPlugins.ProvidersAsync(ReplExtensionPointName.ContextProvider, token)
                .ConfigureAwait(false);
            if (parts.Length == 1)
                return new(providers.Where(item => item.Name.StartsWith(parts[0], StringComparison.OrdinalIgnoreCase))
                    .Take(32).Select(item => $"@{item.Name}/").ToArray(), baseline.TokenStart, baseline.TokenEnd);
            if (request.SessionId is null || parts[1].Length > 256 ||
                providers.FirstOrDefault(item => item.Name == parts[0]) is not { } provider) return baseline;
            var sessionId = ResolveSession(request.SessionId).Id.Value.ToString("N");
            var choices = await ProviderMatchesAsync(plugins, provider,
                new("suggest", provider.Name, parts[1], sessionId), token, workspaceRoot).ConfigureAwait(false);
            return new([], baseline.TokenStart, baseline.TokenEnd, choices.Select(name =>
                new FrontendPluginContext(provider.Name, name, plugins.ContextReference(provider, sessionId, name))).ToArray());
        }
        if (!before.StartsWith('/')) return baseline;
        if (!before.Any(char.IsWhiteSpace))
        {
            var commandProviders = await scopedPlugins.ProvidersAsync(ReplExtensionPointName.Command, token)
                .ConfigureAwait(false);
            var commands = commandProviders.Select(item => "/" + item.Name)
                .Where(name => name.StartsWith(before, StringComparison.OrdinalIgnoreCase));
            return baseline with
            {
                Matches = baseline.Matches.Concat(commands)
                    .Distinct(StringComparer.Ordinal).Take(128).ToArray()
            };
        }
        if (await scopedPlugins.FindCommandAsync(before, token).ConfigureAwait(false) is not { } command || before.Length > 4096) return baseline;
        var id = request.SessionId is null ? null : ResolveSession(request.SessionId).Id.Value.ToString("N");
        var matches = await ProviderMatchesAsync(plugins, command,
            new("complete", command.Name, before[(command.Name.Length + 1)..].TrimStart(), id), token, workspaceRoot).ConfigureAwait(false);
        return baseline with { Matches = matches };
    }

    private static async Task<string[]> ProviderMatchesAsync(PluginHostManager plugins,
        PluginHostManager.Provider provider, PluginProviderRequest request, CancellationToken token,
        string? workspaceRoot = null)
    {
        var reply = await plugins.InvokeProviderAsync(provider, request, token, workspaceRoot).ConfigureAwait(false);
        if (reply is not { } value || !value.TryGetProperty("matches", out var matches) ||
            matches.ValueKind != JsonValueKind.Array || matches.GetArrayLength() > 64) return [];
        return matches.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()).OfType<string>()
            .Where(text => text.Length is > 0 and <= 256 && !text.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).Take(32).ToArray();
    }

    /// <summary>Computes command completions for a UTF-16 cursor.</summary>
    /// <exception cref="FrontendFailureException">The model configuration is unavailable.</exception>
    public FrontendCompleteResponse Complete(FrontendCompleteRequest request)
    {
        if (_modelProfiles is null)
        {
            if (_commandExecutor.Plugins is null)
                throw new FrontendFailureException(FrontendErrors.CommandError, "Completion is not available in this host.");
            var local = MaieuticsCommandLanguage.Complete(request.Text, request.Cursor, [], [], []);
            return new(local.Matches, local.TokenStart, local.TokenEnd);
        }

        var completion = MaieuticsCommandLanguage.Complete(
            request.Text,
            request.Cursor,
            _modelProfiles.GetModelProfileSelection().Profiles,
            _modelProfiles.GetCachedAutomaticModelProfiles(),
            _modelProfiles.GetModelSourceIds());
        return new FrontendCompleteResponse(completion.Matches, completion.TokenStart, completion.TokenEnd);
    }

    /// <summary>Gets the managed workspaces container root, or null in single-workspace test hosts.</summary>
    public string? WorkspacesRoot => _workspaces?.Registry.ManagedRoot;

    /// <summary>Gets the foreground session's workspace root when bound.</summary>
    public string? WorkspaceRoot =>
        _workspaces is not null
            ? _sessionManager.GetSessionWorkspaceRoot(_sessionManager.Id)
            : null;

    internal string? GetSessionWorkspaceRoot(string sessionId) =>
        _sessionManager.GetSessionWorkspaceRoot(ResolveSession(sessionId).Id);

    private string? TryResolveSessionWorkspaceRoot(string sessionId) =>
        Guid.TryParseExact(sessionId, "N", out var parsed) && parsed != Guid.Empty
            ? _workspaces?.TryGetWorkspaceRoot(new AgentSessionId(parsed))
            : null;

    /// <summary>Gets the foreground session's wire description — the compatibility alias
    /// behind <c>GET /v1/agent/session</c> and the capabilities payload. Identity and turn
    /// count are read atomically; the title lookup follows the captured identity.</summary>
    public FrontendSessionInfo DescribeSession()
    {
        var (id, turns) = _sessionManager.ForegroundInfo;
        var title = _sessionManager.GetTitleState(id);
        var profile = DescribeProfile(id);
        var retention = _sessionManager.GetSessionRetention(id);
        var workspace = _sessionManager.GetSessionWorkspace(id);
        var workspaceRoot = _sessionManager.GetSessionWorkspaceRoot(id);
        return new FrontendSessionInfo(
            id.Value.ToString("N"),
            turns,
            _sessionManager.PersistenceEnabled,
            title.Title, title.Revision, _sessionManager.Titles.Mode(title), title.Manual, title.Source,
            profile.EffectiveProfileId, profile.OverrideProfileId, profile.EffectiveProfileId,
            DescribeContextUsage(_sessionManager, profile),
            Archived: retention.Archived, Pinned: retention.Pinned,
            Plan: DescribePlan(id.Value.ToString("N")),
            WorkspaceId: workspace?.Id, WorkspaceLabel: workspace?.Label, WorkspaceRoot: workspaceRoot);
    }

    internal IDisposable ReserveWorkspaceMutation(AgentSessionId sessionId)
    {
        try
        {
            return _sessionManager.ReserveMutation(sessionId);
        }
        catch (AgentSessionNotFoundException)
        {
            throw new FrontendFailureException(FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        }
        catch (AgentTurnInProgressException)
        {
            throw new FrontendFailureException(FrontendErrors.Busy,
                "This session has an active mutation. Wait for it to settle before restoring a checkpoint.");
        }
    }

    /// <summary>Whether one committed run is visible in a session's fork lineage. Used to
    /// scope persisted workspace checkpoints addressed from a fork.</summary>
    internal bool HasCommittedRun(string sessionId, AgentRunId runId)
    {
        var session = ResolveSession(sessionId);
        return _sessionManager.FindCommittedTurn(session.Id, runId) is not null ||
               session.GetTranscriptSnapshot().Turns.Any(turn => turn.RunId == runId);
    }

    /// <summary>Whether one session has a stored row, without mutating the live set
    /// (existence checks for socket handshakes).</summary>
    public bool SessionExists(string sessionId)
    {
        var id = ParseSessionId(sessionId);
        return _sessionManager.FindDescriptor(id) is not null || _sessionManager.IsLive(id);
    }

    /// <summary>Gets one session's wire description, resolving it lazily when it is stored
    /// but not live. Addressing a session never moves the foreground.</summary>
    /// <exception cref="FrontendFailureException">The session id is invalid or unknown.</exception>
    public FrontendSessionInfo DescribeSession(string sessionId)
    {
        var session = ResolveSession(sessionId);
        var title = _sessionManager.GetTitleState(session.Id);
        var profile = DescribeProfile(session.Id);
        var retention = _sessionManager.GetSessionRetention(session.Id);
        var workspace = _sessionManager.GetSessionWorkspace(session.Id);
        var workspaceRoot = _sessionManager.GetSessionWorkspaceRoot(session.Id);
        return new FrontendSessionInfo(
            session.Id.Value.ToString("N"),
            session.GetTranscriptSnapshot().Turns.Length,
            _sessionManager.PersistenceEnabled,
            title.Title, title.Revision, _sessionManager.Titles.Mode(title), title.Manual, title.Source,
            profile.EffectiveProfileId, profile.OverrideProfileId, profile.EffectiveProfileId,
            DescribeContextUsage(session, profile),
            FrontendTranscriptMapper.ToSessionUsage(_sessionManager.ReadSessionTurnUsages(session.Id)),
            retention.Archived, retention.Pinned,
            DescribePlan(session.Id.Value.ToString("N")),
            WorkspaceId: workspace?.Id, WorkspaceLabel: workspace?.Label, WorkspaceRoot: workspaceRoot);
    }

    /// <summary>Subscribes one socket to the session's typed history notifications. The session
    /// must exist (live or stored); the observer runs on the committing thread and must only
    /// hand the notification to its own transport.</summary>
    internal IDisposable SubscribeHistory(string sessionId, IAgentHistoryObserver observer)
    {
        return ResolveSession(sessionId).SubscribeHistory(observer);
    }

    private FrontendContextUsage DescribeContextUsage(IAgentSession session, FrontendSessionProfile profile)
    {
        var capacity = _modelProfiles?.GetContextWindow(profile.EffectiveProfileId);
        var usage = session.GetContextUsage(capacity);
        return new FrontendContextUsage(
            usage.UsedTokens,
            usage.CapacityTokens,
            usage.Ratio,
            usage.RetainedTurns);
    }

    /// <summary>Gets the memory capability for the capabilities payload, or null when the host
    /// has no memory store.</summary>
    internal bool HasMemory => _memory is not null;

    /// <summary>Lists both memory scopes after resolving the addressed session, so the route
    /// keeps the same typed 404 as every other session-addressed endpoint.</summary>
    internal FrontendMemoryList ListMemory(string sessionId)
    {
        var session = ResolveSession(sessionId);
        var store = RequireMemory();
        var notes = new List<FrontendMemoryNote>();
        foreach (var scope in new[] { MemoryScope.User, MemoryScope.Project })
            notes.AddRange(store.List(scope, session.Id).Select(note => ToMemoryNote(scope, note)));
        return new FrontendMemoryList([.. notes]);
    }

    internal FrontendMemoryWriteResponse WriteMemory(string sessionId, FrontendMemoryWriteRequest request)
    {
        var session = ResolveSession(sessionId);
        var scope = MemoryStore.ParseScope(request.Scope) ??
                    throw new FrontendFailureException(
                        FrontendErrors.InvalidRequest, "Memory scope must be 'user' or 'project'.");
        try
        {
            var workspaceRoot = scope == MemoryScope.Project && _workspaces is not null
                ? _workspaces.Resolve(session.Id).RootPath
                : null;
            var note = RequireMemory().Write(scope, request.Id, request.Text, session.Id, workspaceRoot);
            return new FrontendMemoryWriteResponse(ToMemoryNote(scope, note));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    internal FrontendMemoryDeleteResponse DeleteMemory(string sessionId, string id, string? scopeText)
    {
        var session = ResolveSession(sessionId);
        var scope = MemoryStore.ParseScope(scopeText) ??
                    throw new FrontendFailureException(
                        FrontendErrors.InvalidRequest, "Memory scope must be 'user' or 'project'.");
        return new FrontendMemoryDeleteResponse(RequireMemory().Delete(scope, id, session.Id));
    }

    private MemoryStore RequireMemory()
    {
        return _memory ?? throw new FrontendFailureException(
            "memory_unavailable", "This host does not expose persistent memory.");
    }

    private static FrontendMemoryNote ToMemoryNote(MemoryScope scope, MemoryNote note)
    {
        return new FrontendMemoryNote(
            note.Id,
            MemoryStore.ScopeName(scope),
            note.Text,
            note.CreatedAt,
            note.UpdatedAt);
    }

    internal bool HasProfileSelection => _modelProfiles is not null;

    internal FrontendSessionProfile DescribeProfile(AgentSessionId id)
    {
        if (_modelProfiles is not { } models) return new(null, null);
        var requested = _sessionManager.GetProfileOverride(id);
        return new(requested, models.ResolveEffectiveProfileId(requested));
    }

    internal FrontendSessionProfile ChangeProfile(string sessionId, string? profileId)
    {
        var id = ResolveSession(sessionId).Id;
        try
        {
            _sessionManager.SetProfileOverride(id, profileId);
            return DescribeProfile(id);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    private static readonly Task NeverProfileChange =
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;

    internal (Task Session, Task Runtime) ObserveProfileChanges() =>
        (_sessionManager.ObserveProfileChanges(), _modelProfiles?.ObserveProfileChanges() ?? NeverProfileChange);

    internal Task WaitForTitleChangeAsync(string sessionId, long revision, CancellationToken token) =>
        _sessionManager.Titles.WaitForChangeAsync(ParseSessionId(sessionId), revision, token);

    internal FrontendInteractionSettings InteractionSettings(string sessionId)
    {
        var settings = _sessionManager.InteractionFor(ResolveSession(sessionId).Id);
        return new FrontendInteractionSettings(settings.HumanRequests, settings.ImageOutput);
    }

    internal FrontendInteractionSettings ChangeInteractionSettings(string sessionId, FrontendInteractionRequest request)
    {
        var id = ResolveSession(sessionId).Id;
        try
        {
            var settings = _sessionManager.ChangeInteraction(id, request.HumanRequests, request.ImageOutput);
            return new FrontendInteractionSettings(settings.HumanRequests, settings.ImageOutput);
        }
        catch (AgentSessionNotFoundException)
        {
            throw new FrontendFailureException(FrontendErrors.NotFound, $"No live session matches '{sessionId}'.");
        }
    }

    internal async Task<FrontendSessionInfo> ChangeTitlePolicyAsync(string sessionId, FrontendTitlePolicyRequest request, CancellationToken token)
    {
        var session = ResolveSession(sessionId);
        if (request.Mode is not null && request.Regenerate)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Choose a mode change or regeneration, not both.");
        try
        {
            if (request.Mode is { } mode) _sessionManager.Titles.SetMode(session.Id, mode);
            if (request.Regenerate) await _sessionManager.Titles.RegenerateAsync(session.Id, token).ConfigureAwait(false);
        }
        catch (ArgumentException exception) { throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message); }
        return DescribeSession(sessionId);
    }

    /// <summary>Resolves the addressed session: live → use; stored → lazy-resume; otherwise
    /// a typed 404. This replaces the old active-session gate.</summary>
    private IAgentSession ResolveSession(string sessionId)
    {
        var id = ParseSessionId(sessionId);
        try
        {
            return _sessionManager.Resolve(id);
        }
        catch (AgentSessionNotFoundException)
        {
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    /// <summary>Resolves the addressed session to its identity for session-scoped surfaces
    /// that outlive one request's view projection.</summary>
    internal AgentSessionId ResolveSessionId(string sessionId) => ResolveSession(sessionId).Id;

    /// <summary>Lists stored sessions across family databases. Archived sessions are hidden
    /// from the default conversation list; the archive view opts back in.</summary>
    public IReadOnlyList<FrontendStoredSession> ListStoredSessions(bool includeArchived = false)
    {
        return _sessionManager.ListStoredSessions()
            .Where(session => includeArchived || !session.Archived)
            .Select(session => new FrontendStoredSession(
                session.Id.Value.ToString("N"),
                session.TurnCount,
                session.CreatedAt,
                session.LastActivityAt,
                session.Title,
                session.Preview,
                session.WorkspaceRoot,
                session.ParentSessionId?.Value.ToString("N"),
                session.ForkPointSeq,
                session.Archived,
                session.Pinned,
                session.WorkspaceId,
                session.WorkspaceLabel))
            .ToArray();
    }

    /// <summary>Sets or clears one session's manual title. Not active-session-gated: renaming
    /// an old session from a tree view is the primary surface.</summary>
    /// <exception cref="FrontendFailureException">The session id is invalid or the title
    /// exceeds the length cap.</exception>
    public FrontendRenameResponse Rename(string sessionId, string title)
    {
        var id = ParseSessionId(sessionId);
        string? stored;
        try
        {
            stored = _sessionManager.SetTitle(id, title);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }

        return new FrontendRenameResponse(id.Value.ToString("N"), stored);
    }

    /// <summary>Sets or clears one session's archive flag. Metadata-only: the history and
    /// resumability are unchanged. Not active-session-gated — the session tree archives old
    /// conversations.</summary>
    /// <exception cref="FrontendFailureException">The session id is invalid or unknown.</exception>
    public FrontendSessionInfo SetArchived(string sessionId, bool archived)
    {
        var id = ResolveSession(sessionId).Id;
        if (!_sessionManager.SetSessionRetention(id, archived: archived))
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        return DescribeSession(id.Value.ToString("N"));
    }

    /// <summary>Sets or clears one session's pin flag. Metadata-only and not
    /// active-session-gated.</summary>
    /// <exception cref="FrontendFailureException">The session id is invalid or unknown.</exception>
    public FrontendSessionInfo SetPinned(string sessionId, bool pinned)
    {
        var id = ResolveSession(sessionId).Id;
        if (!_sessionManager.SetSessionRetention(id, pinned: pinned))
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        return DescribeSession(id.Value.ToString("N"));
    }

    /// <summary>Deletes one stored session from the recovery surface. The transcript rows stay
    /// as a fork parent's lineage, so a session that other sessions fork from is refused with
    /// a typed conflict instead of silently breaking them. Deleting the current session
    /// starts and returns a fresh foreground, optionally associated with the editor workspace
    /// supplied by the deleting client.</summary>
    /// <exception cref="FrontendFailureException">The session id is invalid or unknown
    /// (<c>not_found</c>), has forks (<c>session_has_children</c>), or is running
    /// (<c>session_busy</c>).</exception>
    public FrontendSessionDeleteResponse Delete(
        string sessionId,
        FrontendSessionWorkspaceRequest? workspaceRequest = null)
    {
        var replacementWorkspace = ParseWorkspace(workspaceRequest, allowAbsent: true);
        var session = ResolveSession(sessionId);
        var id = session.Id;
        if (session.IsRunInProgress)
            throw new FrontendFailureException(
                "session_busy", "The session is running; stop it before deleting it.");
        var wasForeground = _sessionManager.Id == id;
        var outcome = _sessionManager.DeleteSession(id, replacementWorkspace);
        switch (outcome)
        {
            case SessionDeleteOutcome.Deleted:
                break;
            case SessionDeleteOutcome.HasChildren:
                throw new FrontendFailureException(
                    "session_has_children",
                    "Another session forks from this one, so its history must stay.");
            case SessionDeleteOutcome.Busy:
                throw new FrontendFailureException(
                    "session_busy", "The session is running; stop it before deleting it.");
            default:
                throw new FrontendFailureException(
                    FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        }

        var key = id.Value.ToString("N");
        var replacement = wasForeground ? DescribeSession() : null;
        ForgetSessionState(key, deleted: true);
        return new FrontendSessionDeleteResponse(key, replacement);
    }

    /// <summary>Drops one deleted session's cached projection and settled run hub so the bounded
    /// caches do not retain a session that can no longer be addressed. A view still holding
    /// reservations or subscribers is left for its own lifecycle.</summary>
    internal void ForgetSessionState(string key, bool deleted)
    {
        lock (_viewsGate)
        {
            if (_views.TryGetValue(key, out var view) && (deleted || view.CanEvict))
                _views.Remove(key);
        }

        _runStreams.Forget(key);
    }

    /// <summary>Starts a new session and makes it the foreground. The returned
    /// description is always the created session, even under concurrent switches.</summary>
    public FrontendSessionInfo StartNew(FrontendSessionWorkspaceRequest? request = null)
    {
        var workspace = ParseWorkspace(request, allowAbsent: true);
        var workspaceRoot = request?.WorkspaceRoot?.Trim();
        if (workspaceRoot is { Length: 0 }) workspaceRoot = null;
        try
        {
            var id = _sessionManager.StartNew(workspace, workspaceRoot);
            return DescribeSession(id.Value.ToString("N"));
        }
        catch (Exception exception) when (
            exception is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    /// <summary>Associates an unassociated session with an editor workspace. Sessions that
    /// already carry ownership are never reassigned.</summary>
    public FrontendSessionInfo AssignWorkspace(string sessionId, FrontendSessionWorkspaceRequest? request)
    {
        var workspace = ParseWorkspace(request, allowAbsent: false) ??
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest, "workspaceId and workspaceLabel are required.");
        var workspaceRoot = request?.WorkspaceRoot?.Trim();
        if (workspaceRoot is { Length: 0 }) workspaceRoot = null;
        var id = ResolveSession(sessionId).Id;
        try
        {
            if (!_sessionManager.AssignWorkspace(id, workspace, workspaceRoot))
                throw new FrontendFailureException(
                    "workspace_already_assigned",
                    "The session already belongs to an editor workspace.");
        }
        catch (Exception exception) when (
            exception is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
        return DescribeSession(id.Value.ToString("N"));
    }

    private static SessionWorkspaceAssociation? ParseWorkspace(
        FrontendSessionWorkspaceRequest? request, bool allowAbsent)
    {
        if (request is null) return null;
        var id = request.WorkspaceId?.Trim();
        var label = request.WorkspaceLabel?.Trim();
        if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(label))
        {
            if (allowAbsent) return null;
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest, "workspaceId and workspaceLabel are required.");
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(label) ||
            id.Length > 2048 || label.Length > 200 ||
            id.Any(char.IsControl) || label.Any(char.IsControl))
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest,
                "workspaceId and workspaceLabel must both be non-empty and bounded.");
        return new SessionWorkspaceAssociation(id, label);
    }

    /// <summary>Forks a stored session and makes the fork the active session. Not
    /// active-session-gated: forking an old session from a notebook view is the primary
    /// surface (the run-rewind flow). An optional profile override switches the model
    /// profile first, so the fork's first turn runs on it (regenerate-with-model).</summary>
    /// <exception cref="FrontendFailureException">Persistence is disabled, the session id or
    /// fork point is invalid, the source is unknown, the referenced run never committed, or
    /// the requested profile is unknown.</exception>
    public Task<FrontendForkResponse> ForkAsync(
        string sessionId,
        FrontendForkRequest request,
        CancellationToken cancellationToken)
    {
        var fork = CreateFork(sessionId, request, cancellationToken);
        return Task.FromResult(DescribeFork(fork));
    }

    internal AgentSessionId CreateFork(
        string sessionId,
        FrontendForkRequest request,
        CancellationToken cancellationToken)
    {
        var id = ParseSessionId(sessionId);

        var forkPointSeq = ResolveForkPointSeq(id, request);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _sessionManager.Fork(id, forkPointSeq, profileId: request.ProfileId);
        }
        catch (AgentSessionNotFoundException)
        {
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    internal FrontendForkResponse DescribeFork(AgentSessionId id)
    {
        var title = _sessionManager.FindDescriptor(id)?.Title;
        RefreshCachedBranchNavigation();
        return new FrontendForkResponse(id.ToString(), title);
    }

    /// <summary>Recomputes inline sibling navigation for every cached projection after a fork
    /// changed the branch graph. The branch index is built once; each view updates only its own
    /// boundaries, and an unchanged target produces no operation.</summary>
    private void RefreshCachedBranchNavigation()
    {
        var index = BuildBranchIndex();
        if (index is null) return;
        List<(FrontendConversationView View, AgentSessionId Id)> views = [];
        lock (_viewsGate)
        {
            foreach (var (key, view) in _views)
                if (Guid.TryParseExact(key, "N", out var parsed))
                    views.Add((view, new AgentSessionId(parsed)));
        }

        foreach (var (view, id) in views)
        {
            view.RefreshBranchNavigation(target =>
            {
                var navigation = index.NavigationFor(id, target.KeepCount);
                return navigation == target.Navigation ? target : target with { Navigation = navigation };
            });
        }
    }

    /// <summary>Lists the selectable model profiles (configured profiles plus cached automatic
    /// discovered models) so frontends can offer complete model pickers without scraping command
    /// output.</summary>
    /// <exception cref="FrontendFailureException">The model configuration is unavailable.</exception>
    public IReadOnlyList<FrontendModelProfile> ListModelProfiles()
    {
        if (_modelProfiles is null)
            throw new FrontendFailureException(
                FrontendErrors.CommandError, "Model profiles are not available in this host.");

        var selection = _modelProfiles.GetModelProfileSelection();
        var result = new List<FrontendModelProfile>(selection.Profiles.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coveredSourceModels = new HashSet<(string SourceId, string Model)>(SourceModelEqualityComparer.Instance);

        foreach (var profile in selection.Profiles)
        {
            seenIds.Add(profile.Id);
            if (!string.IsNullOrWhiteSpace(profile.SourceId))
                coveredSourceModels.Add((profile.SourceId, profile.Model));
            result.Add(new FrontendModelProfile(
                profile.Id, profile.Provider, profile.Model, profile.IsSelected));
        }

        foreach (var automatic in _modelProfiles.GetCachedAutomaticModelProfiles())
        {
            if (seenIds.Contains(automatic.Id)) continue;
            if (!automatic.IsSelected &&
                !string.IsNullOrWhiteSpace(automatic.SourceId) &&
                coveredSourceModels.Contains((automatic.SourceId, automatic.Model)))
                continue;

            seenIds.Add(automatic.Id);
            result.Add(new FrontendModelProfile(
                automatic.Id, automatic.Provider, automatic.Model, automatic.IsSelected));
        }

        return result.ToArray();
    }

    /// <summary>Lists selectable model profiles, optionally warming uncached discovery sources
    /// with a bounded per-source timeout before building the catalog.</summary>
    public async Task<IReadOnlyList<FrontendModelProfile>> ListModelProfilesAsync(
        bool discover,
        CancellationToken cancellationToken)
    {
        if (_modelProfiles is null)
            throw new FrontendFailureException(
                FrontendErrors.CommandError, "Model profiles are not available in this host.");

        if (discover && _modelProfiles is MaieuticsModelCatalog catalog)
        {
            await catalog
                .WarmUncachedModelDiscoveryAsync(TimeSpan.FromSeconds(3), cancellationToken)
                .ConfigureAwait(false);
        }

        return ListModelProfiles();
    }

    private sealed class SourceModelEqualityComparer : IEqualityComparer<(string SourceId, string Model)>
    {
        internal static readonly SourceModelEqualityComparer Instance = new();

        public bool Equals((string SourceId, string Model) x, (string SourceId, string Model) y) =>
            string.Equals(x.SourceId, y.SourceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string SourceId, string Model) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SourceId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Model));
    }

    /// <summary>Lists the configured model source identifiers for the discovery/probe triggers.</summary>
    public IReadOnlyList<string> ListModelSources()
    {
        return _modelProfiles?.GetModelSourceIds() ?? [];
    }

    /// <summary>Refreshes one source's model listing for the GUI and VS Code surfaces.</summary>
    public async Task<FrontendModelDiscoveryResponse[]> DiscoverModelsAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (_modelProfiles is null)
            throw new FrontendFailureException(
                FrontendErrors.CommandError, "Model profiles are not available in this host.");

        var groups = await _modelProfiles
            .GetDiscoveredModelsAsync(sourceId, refresh: true, cancellationToken)
            .ConfigureAwait(false);
        if (groups.Count == 0 && _reloader is not null)
        {
            await _reloader.ReloadNowAsync(cancellationToken).ConfigureAwait(false);
            groups = await _modelProfiles
                .GetDiscoveredModelsAsync(sourceId, refresh: true, cancellationToken)
                .ConfigureAwait(false);
        }
        return groups.Select(group => new FrontendModelDiscoveryResponse(
                group.SourceId,
                group.Provider,
                group.Failure switch
                {
                    ModelDiscoveryFailureKind.ProviderError => "provider_error",
                    _ => null
                },
                group.Models.Select(model => new FrontendDiscoveredModel(
                    model.Id,
                    model.OwnedBy,
                    model.CreatedAt,
                    model.ContextWindow,
                    model.MaxOutputTokens,
                    [.. model.InputModalities],
                    [.. model.OutputModalities],
                    [.. model.GenerationMethods])).ToArray()))
            .ToArray();
    }

    /// <summary>Runs the explicitly triggered endpoint probe and returns the persisted result.</summary>
    public async Task<FrontendEndpointProbe> ProbeEndpointAsync(
        string sourceId,
        string? model,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (_modelProfiles is null)
            throw new FrontendFailureException(
                FrontendErrors.CommandError, "Model profiles are not available in this host.");

        try
        {
            var entry = await _modelProfiles
                .ProbeEndpointAsync(sourceId, model, cancellationToken)
                .ConfigureAwait(false);
            return ToWireProbe(entry);
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    /// <summary>Lists the unexpired endpoint probe cache entries.</summary>
    public IReadOnlyList<FrontendEndpointProbe> ListEndpointProbes()
    {
        if (_modelProfiles is null) return [];
        return _modelProfiles.GetEndpointProbes().Select(ToWireProbe).ToArray();
    }

    /// <summary>Clears the endpoint probe cache.</summary>
    public void ClearEndpointProbes()
    {
        _modelProfiles?.ClearEndpointProbes();
    }

    private static FrontendEndpointProbe ToWireProbe(EndpointProbeEntry entry)
    {
        return new FrontendEndpointProbe(
            entry.Endpoint,
            entry.Model,
            entry.ProbedAt,
            entry.Capabilities.Responses,
            entry.Capabilities.ChatCompletions,
            entry.Capabilities.FunctionCalling,
            entry.Capabilities.StrictSchema,
            entry.Capabilities.ApplyPatch,
            entry.Capabilities.ImageInput,
            entry.Capabilities.Reasoning,
            entry.Capabilities.PromptCaching,
            [.. entry.Negative],
            entry.Detail);
    }

    /// <summary>Converts the fork request's run id or sequence into the number of the source's
    /// committed turns the fork keeps. A run id names the turn the fork rewinds to, so the
    /// fork re-runs that turn as its own first one. Run ids are accepted in any textual
    /// representation (matching the command surface).</summary>
    private int ResolveForkPointSeq(AgentSessionId id, FrontendForkRequest request)
    {
        if (request.Seq is { } seq) return seq;

        if (!Guid.TryParse(request.RunId, out var runGuid) || runGuid == Guid.Empty)
            throw new FrontendFailureException(
                FrontendErrors.InvalidRequest, "The fork request must carry a runId or a seq.");

        if (_sessionManager.FindCommittedTurn(id, new AgentRunId(runGuid)) is { } turn) return turn.KeepCount - 1;
        throw new FrontendFailureException(
            FrontendErrors.NotFound,
            $"No committed turn of '{id.Value.ToString("N")}' matches run '{request.RunId}'.");
    }

    /// <summary>Snapshots the stored session descriptors that decide which sessions share a fork
    /// point. Null when persistence is off, because forks cannot exist without stored history.</summary>
    private BranchIndex? BuildBranchIndex(AgentSessionId? member = null)
    {
        if (!_sessionManager.PersistenceEnabled) return null;
        var descriptors = member is { } id ? _sessionManager.ListFamily(id) : _sessionManager.ListStoredSessions();
        if (descriptors.Count == 0) return null;
        var byId = new Dictionary<string, AgentSessionDescriptor>(descriptors.Count, StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
            byId[descriptor.Id.Value.ToString("N")] = descriptor;
        return new BranchIndex(byId);
    }

    /// <summary>Resolves inline sibling-branch navigation from the stored descriptor graph: a
    /// turn boundary belongs to the lineage member that owns its last turn, and the sessions
    /// forking from that member at the same boundary are its siblings.</summary>
    private sealed class BranchIndex(IReadOnlyDictionary<string, AgentSessionDescriptor> byId)
    {
        private const int MaximumBranches = 32;
        private const int MaximumChainDepth = 64;

        /// <summary>Describes the branch point after <paramref name="keepCount" /> committed
        /// turns, or null when the boundary is unknown, unbranched, or over the bound.</summary>
        internal FrontendBranchNavigation? NavigationFor(AgentSessionId sessionId, int keepCount)
        {
            if (keepCount <= 0) return null;
            var key = sessionId.Value.ToString("N");
            if (!byId.TryGetValue(key, out var addressed)) return null;

            var owner = addressed;
            for (var depth = 0; depth < MaximumChainDepth; depth++)
            {
                if (owner.ForkPointSeq is not { } forkPoint || keepCount > forkPoint) break;
                if (owner.ParentSessionId is not { } parentId ||
                    !byId.TryGetValue(parentId.Value.ToString("N"), out var parent)) return null;
                owner = parent;
            }

            var options = new List<FrontendBranchSibling>(2) { ToSibling(owner) };
            foreach (var child in byId.Values
                         .Where(candidate =>
                             candidate.ParentSessionId == owner.Id && candidate.ForkPointSeq == keepCount)
                         .OrderBy(static candidate => candidate.CreatedAt)
                         .ThenBy(static candidate => candidate.Id.Value.ToString("N"), StringComparer.Ordinal))
                options.Add(ToSibling(child));
            if (options.Count is 1 || options.Count > MaximumBranches) return null;

            var selected = -1;
            string? cursor = key;
            for (var depth = 0; depth < MaximumChainDepth && cursor is not null; depth++)
            {
                var index = options.FindIndex(option =>
                    string.Equals(option.SessionId, cursor, StringComparison.Ordinal));
                if (index >= 0)
                {
                    selected = index;
                    break;
                }

                cursor = byId.TryGetValue(cursor, out var descriptor) &&
                         descriptor.ParentSessionId is { } parent
                    ? parent.Value.ToString("N")
                    : null;
            }
            if (selected < 0) return null;

            var marked = options
                .Select((option, index) => option with { Current = index == selected })
                .ToArray();
            return new FrontendBranchNavigation(selected + 1, marked.Length, marked);
        }

        private static FrontendBranchSibling ToSibling(AgentSessionDescriptor descriptor)
        {
            var id = descriptor.Id.Value.ToString("N");
            return new FrontendBranchSibling(id, descriptor.Title ?? descriptor.Preview ?? id[..8], Current: false);
        }
    }

    private FrontendBranchTarget? FindBranchTarget(AgentSessionId id, AgentRunId run)
    {
        if (_sessionManager.FindCommittedTurn(id, run) is not { } target) return null;
        var turns = _sessionManager.Resolve(id).GetTranscriptSnapshot().Turns;
        var latestTruncated = turns.Length > 0 && turns[^1].RunId == run && turns[^1].Truncated;
        return new FrontendBranchTarget(run.ToString(), target.KeepCount, target.Input is not null,
            Truncated: latestTruncated,
            CanContinue: latestTruncated,
            Navigation: BuildBranchIndex(id)?.NavigationFor(id, target.KeepCount));
    }

    internal FrontendCommittedInput GetCommittedInput(string sessionId, string runId)
    {
        var id = ParseSessionId(sessionId);
        if (!Guid.TryParseExact(runId, "N", out var parsed) || parsed == Guid.Empty)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid run id.");
        if (_sessionManager.FindCommittedTurn(id, new AgentRunId(parsed)) is not { } target)
            throw new FrontendFailureException(FrontendErrors.NotFound, "No eligible committed turn matches the run.");
        return new(new FrontendBranchTarget(parsed.ToString("N"), target.KeepCount, target.Input is not null,
                Navigation: BuildBranchIndex(id)?.NavigationFor(id, target.KeepCount)),
            target.Input is { } input ? FrontendTranscriptMapper.ToInput(input) : null);
    }

    internal FrontendHistoryLocation LocateHistory(string sessionId, string runId, int messageIndex,
        string? query = null, int occurrence = 0, int? occurrenceCount = null)
    {
        if (!Guid.TryParseExact(runId, "N", out var parsed) || parsed == Guid.Empty || messageIndex < 0 ||
            occurrence < 0 || occurrenceCount is < 0)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid history target.");
        if (query is not null && (string.IsNullOrWhiteSpace(query) || query.Length > 256))
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Search requires 1–256 characters.");
        var session = ResolveSession(sessionId);
        using var reservation = OpenConversation(session);
        var run = new AgentRunId(parsed);
        var turn = session.GetTranscriptSnapshot().Turns.FirstOrDefault(item => item.RunId == run);
        var stored = turn is null ? _sessionManager.FindCommittedTurn(session.Id, run) : null;
        if (turn is null && stored is null)
            return new(false);
        var location = reservation.View.Locate(run.ToString(), messageIndex);
        if (location.Available || messageIndex == 0)
            return location with
            {
                Query = query,
                Occurrence = query is null ? null : occurrence,
                OccurrenceCount = query is null ? null : occurrenceCount
            };
        if (turn is null && stored is { } boundary)
            turn = _sessionManager.ReadStoredHistory(session.Id, boundary.KeepCount - 1, 1, null)?.Turns.FirstOrDefault();
        if (turn is null || messageIndex >= turn.Messages.Count) return new(false);
        var located = reservation.View.Locate(run.ToString(), messageIndex,
            FrontendTranscriptMapper.ToMessage(turn.Messages[messageIndex]));
        return located with
        {
            Query = query,
            Occurrence = query is null ? null : occurrence,
            OccurrenceCount = query is null ? null : occurrenceCount
        };
    }

    /// <summary>Resumes a stored session and makes it active.</summary>
    /// <exception cref="FrontendFailureException">Persistence is disabled or the session is unknown.</exception>
    public FrontendSessionInfo Resume(string sessionId)
    {
        var id = ParseSessionId(sessionId);
        try
        {
            _sessionManager.Resume(id);
        }
        catch (AgentSessionNotFoundException)
        {
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No stored session matches '{sessionId}'.");
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }

        return DescribeSession(sessionId);
    }

    /// <summary>Prunes unreferenced objects.</summary>
    public int PruneObjects(string sessionId, int graceHours)
    {
        ResolveSession(sessionId);
        try
        {
            return _sessionManager.PruneObjects(TimeSpan.FromHours(graceHours));
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    /// <summary>Rebuilds the derived object view.</summary>
    public int RepairObjectView(string sessionId)
    {
        ResolveSession(sessionId);
        try
        {
            return _sessionManager.RepairObjectView();
        }
        catch (ArgumentException exception)
        {
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, exception.Message);
        }
    }

    /// <summary>Gets the authoritative committed history of a session, lazily resuming it
    /// when stored but not live.</summary>
    public FrontendTranscript GetTranscript(string sessionId)
    {
        var session = ResolveSession(sessionId);
        return FrontendTranscriptMapper.ToTranscript(session.GetTranscriptSnapshot());
    }

    /// <summary>
    ///     Submits one Agent turn. The run starts and its pump runs independently of the
    ///     calling request; the caller receives the run id immediately. The cancellation
    ///     token aborts only the pre-run handshake inside the session (its entry guard
    ///     and profile lease acquisition); a started run never observes it.
    /// </summary>
    /// <exception cref="FrontendFailureException">Concurrent turn, a previous turn still
    /// settling (typed busy; the submission is recoverable), inactive session, missing
    /// model configuration, or an attachment marker whose object is not in the store.</exception>
    public Task<FrontendTurnAccepted> StartTurnAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken) =>
        StartSubmissionAsync(sessionId, FrontendTurnSubmission.Create(text, null, MaxInputCharacters), cancellationToken);

    /// <summary>Starts one captured legacy or structured submission through the same session gate.
    /// <paramref name="admit" />, when supplied, observes the session under the same admission
    /// serialization that starts the run, so a guarded append can never target a transcript that
    /// a concurrently admitted turn moved out from under it.</summary>
    public async Task<FrontendTurnAccepted> StartSubmissionAsync(
        string sessionId,
        FrontendTurnSubmission submission,
        CancellationToken cancellationToken,
        Func<IAgentSession, bool>? admit = null)
    {
        var session = ResolveSession(sessionId);
        var canonicalSessionId = session.Id.Value.ToString("N");
        ValidateTurnConfiguration();
        var plugins = _commandExecutor.Plugins;
        var generationEpoch = plugins?.GenerationEpoch ?? 0;
        var prepared = await submission.GetOrPrepareAsync(
            generationEpoch,
            canonicalSessionId,
            token => PrepareSubmissionAsync(submission, canonicalSessionId, token),
            cancellationToken).ConfigureAwait(false);
        var turn = prepared.Turn;
        // Pin before starting the producer: even a turn completing immediately cannot fall
        // between transcript seeding and the run's synchronous frontend projection tap.
        using var admission = ReserveConversationForRun(session);
        var stripe = _admissionStripes[
            (int)((uint)session.Id.Value.GetHashCode() % (uint)_admissionStripes.Length)];
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        IAgentRun run;
        try
        {
            if (admit is not null && !admit(session))
                throw new FrontendFailureException(
                    "turn_not_latest",
                    "The interrupted turn stopped being the latest turn before the continuation was admitted.");
            run = await session
                .StartTurnAsync(turn, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AgentTurnInProgressException exception)
        {
            // The session's single-run gate is held by an in-flight run. This is the typed
            // "direct turns are never queued" rejection (invariant 4) and shares its
            // agent_busy code with the still-settling path below, which is a different cause
            // with a different remedy; name which one this is.
            _logger.LogWarning(
                "Rejected a direct turn for session {SessionId}: another run holds the single-run gate ({Code}).",
                sessionId,
                FrontendErrors.Busy);
            throw new FrontendFailureException(FrontendErrors.Busy, exception.Message);
        }
        catch (AgentException exception)
        {
            var code = FrontendErrors.MapAgentException(exception);
            _logger.LogWarning(
                exception,
                "Rejected a direct turn for session {SessionId} with agent code {Code}.",
                sessionId,
                code);
            throw new FrontendFailureException(code, exception.Message);
        }
        finally
        {
            stripe.Release();
        }

        var stream = FrontendRunStream.Create(session.Id, run, _presentationRouter, _logger);
        FrontendDenoReplPresentationRouter.FrontendPresentationScope scope;
        try
        {
            scope = _presentationRouter.Attach(session.Id, stream);
        }
        catch (InvalidOperationException exception)
        {
            // The previous run's stream is still detaching its presentation scope (a
            // just-settled run). The started run must not linger unwired: it would hold
            // the session's single-run gate and commit its turn with no stream serving
            // it, so fail it (a cancelled run commits nothing) and answer the typed busy
            // code — the submission is recoverable once the settle completes.
            _logger.LogWarning(
                exception,
                "Session {SessionId} rejected run {RunId} as {Code}: the previous run's presentation scope was still attached, so the newly started run was cancelled unwired (it commits nothing).",
                sessionId,
                run.Id,
                FrontendErrors.Busy);
            await FailUnwiredRunAsync(run).ConfigureAwait(false);
            throw new FrontendFailureException(
                FrontendErrors.Busy,
                "The session's previous turn is still settling; retry the submission.");
        }

        var id = session.Id;
        var runId = run.Id;
        Func<FrontendBranchTarget?>? resolve = _sessionManager.PersistenceEnabled
            ? () => FindBranchTarget(id, runId) : null;
        if (admission.Reservation is { View: var view })
        {
            view.Start(runId.Value.ToString("N"), submission.Text);
            stream.AttachViewPublisher(view.Publish);
            if (resolve is not null) stream.AttachCommittedTarget(resolve, view.Publish);
        }
        else
        {
            stream.DeferView(submission.Text, resolve);
        }

        if (_subagentEvents is { } subagentEvents)
        {
            // The tap routes each child to the root session that owns its spawn chain, so the
            // attachment is per run stream and never global; settlement releases it
            // deterministically.
            subagentEvents.Attach(stream);
            stream.AttachSettlementCallback(() => subagentEvents.Detach(stream.SessionId, stream));
        }

        stream.Start(scope);
        _registry.Add(stream);

        _runStreams.Announce(session.Id, stream);
        return new FrontendTurnAccepted(run.Id.Value.ToString("N"));
    }

    /// <summary>The model-facing input a one-click continue submits. The truncated turn itself
    /// stays the canonical history: the continuation is an ordinary new user turn whose
    /// provider request is replayed from the committed transcript, never from provider state.</summary>
    internal const string ContinueInstruction = "Continue from where you stopped.";

    /// <summary>Continues the session's latest truncated turn with one new user turn. The
    /// interrupted turn is not rewritten or rolled back; the continuation appends to the
    /// canonical history and replays provider-neutrally from it.</summary>
    /// <exception cref="FrontendFailureException">The run id is invalid or unknown
    /// (<c>not_found</c>), the turn is not interrupted (<c>turn_not_truncated</c>), it is not
    /// the latest turn (<c>turn_not_latest</c>), or the session's single-run gate is busy
    /// (<c>agent_busy</c>).</exception>
    public async Task<FrontendTurnAccepted> ContinueTurnAsync(
        string sessionId,
        string runId,
        CancellationToken cancellationToken)
    {
        var session = ResolveSession(sessionId);
        if (!Guid.TryParse(runId, out var parsed) || parsed == Guid.Empty)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Invalid run id.");
        var run = new AgentRunId(parsed);
        var turns = session.GetTranscriptSnapshot().Turns;
        var index = -1;
        for (var candidate = 0; candidate < turns.Length; candidate++)
            if (turns[candidate].RunId == run)
            {
                index = candidate;
                break;
            }

        if (index < 0)
            throw new FrontendFailureException(
                FrontendErrors.NotFound, $"No committed turn of this session matches run '{runId}'.");
        if (!turns[index].Truncated)
            throw new FrontendFailureException(
                "turn_not_truncated", "Only an interrupted turn can be continued.");
        if (index != turns.Length - 1)
            throw new FrontendFailureException(
                "turn_not_latest", "Only the latest interrupted turn can be continued.");
        return await StartSubmissionAsync(
                sessionId,
                FrontendTurnSubmission.Create(ContinueInstruction, null, MaxInputCharacters),
                cancellationToken,
                admit: candidate => IsLatestTruncated(candidate, run))
            .ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="run" /> is the session's latest committed turn and that
    /// turn is interrupted. Read under the admission serialization so the continuation appends
    /// to the transcript it validated.</summary>
    private static bool IsLatestTruncated(IAgentSession session, AgentRunId run)
    {
        var turns = session.GetTranscriptSnapshot().Turns;
        return turns.Length > 0 && turns[^1].RunId == run && turns[^1].Truncated;
    }

    /// <summary>The largest object payload the ingest endpoint accepts. Large enough for
    /// notebook-scale images and documents; a bigger transfer is a filesystem object out of
    /// band, not an attachment upload. Internal-settable so integration tests can shrink
    /// the bound instead of allocating a full-size payload.</summary>
    internal long MaxIngestBytes { get; set; } = 32 * 1024 * 1024;

    internal int MaxInputCharacters => _runtimeConfiguration?.MaxInputCharacters is > 0 and var configured
        ? configured
        : new AgentSessionOptions().MaxInputCharacters;

    /// <summary>Asynchronously ingests attachment bytes into the session's object library (the
    /// upload half of the attachment flow) without buffering the full payload in memory.
    /// Content-addressed: identical bytes deduplicate by address. The media type and display name
    /// travel with the marker the frontend writes, so the upload itself carries only bytes.</summary>
    /// <exception cref="FrontendFailureException">Unknown session, an unconfigured object
    /// store, or a payload over <see cref="MaxIngestBytes" />.</exception>
    public async Task<FrontendObjectUploaded> IngestObjectAsync(
        string sessionId,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ResolveSession(sessionId);
        if (await _sessionManager.IngestObjectAsync(content, cancellationToken).ConfigureAwait(false)
            is not { } descriptor)
            throw new FrontendFailureException(
                FrontendErrors.ConfigurationError,
                "The object store is not enabled in this host; attachments are unavailable.");

        return new FrontendObjectUploaded(descriptor.Sha256, descriptor.Size);
    }

    /// <summary>Composes the turn from submitted text: attachment markers are parsed out and
    /// become blob reference data parts (the store supplies the authoritative size), skill
    /// reference markers are parsed from the attachment-free remainder and their bodies are
    /// read fresh through the skill:// plane into framed text parts, prompt references
    /// parse after them and expand through the MCP prompt accessors under the shared
    /// reference-content budget (ADR 0041), and the remaining text stays the text part.
    /// A marker whose object was pruned or never ingested, a skill reference whose name
    /// is not in the catalog, or a prompt reference that cannot resolve or validate,
    /// fails the submission typed before a run starts.</summary>
    private async Task<PreparedSubmission> PrepareSubmissionAsync(
        FrontendTurnSubmission submission,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var prepared = await BuildPreparedTurnAsync(submission, sessionId, cancellationToken).ConfigureAwait(false);
        var maxInput = MaxInputCharacters;
        var baseCharacters = CountTurnInputCharacters(prepared.Turn);
        if (baseCharacters > maxInput)
            throw new FrontendFailureException(
                FrontendErrors.SubmissionTooLarge,
                $"The expanded prompt exceeds the {maxInput} character submission limit.");
        if (_commandExecutor.Plugins is not { } plugins) return prepared;
        var evaluation = await plugins.EvaluateUserPromptSubmitAsync(
            new UserPromptSubmitEvaluateRequest(
                submission.SubmissionId,
                sessionId,
                submission.Text,
                prepared.TemplateName,
                prepared.AttachmentCount,
                TryResolveSessionWorkspaceRoot(sessionId)),
            cancellationToken).ConfigureAwait(false);
        if (!evaluation.Allowed)
            throw new FrontendFailureException(
                FrontendErrors.SubmissionDenied,
                evaluation.Reason ?? "The submission was denied by a policy hook.");

        var turn = prepared.Turn;
        if (evaluation.AdditionalContext is { Count: > 0 } segments)
        {
            var additional = ImmutableArray.CreateBuilder<AIContent>();
            var contextCharacters = 0;
            var totalCharacters = (long)baseCharacters;
            foreach (var segment in segments)
            {
                if (segment.Length > 4_096 || contextCharacters + segment.Length > 8_192)
                {
                    throw new FrontendFailureException(
                        FrontendErrors.SubmissionTooLarge,
                        "The additional user context exceeds the submission limit.");
                }

                contextCharacters += segment.Length;
                const string header = "\n\n[Additional user context]\n";
                var block = header + segment;
                totalCharacters += block.Length;
                if (totalCharacters > maxInput)
                {
                    throw new FrontendFailureException(
                        FrontendErrors.SubmissionTooLarge,
                        $"The submission and its additional user context exceed the {maxInput} character limit.");
                }

                additional.Add(new TextContent(block));
            }

            if (additional.Count > 0)
                turn = new AgentTurn(turn.Contents.AddRange(additional.ToImmutable()))
                {
                    AuthoredInput = turn.AuthoredInput
                };
        }

        return prepared with { Turn = turn };
    }

    private static int CountTurnInputCharacters(AgentTurn turn)
    {
        var characters = 0;
        foreach (var content in turn.Contents)
        {
            characters = checked(characters + content switch
            {
                TextContent text => text.Text.Length,
                DataContent data when
                    string.Equals(data.MediaType, AgentBlobContent.MediaType, StringComparison.OrdinalIgnoreCase)
                    => data.Data.Length,
                _ => 0
            });
        }

        return characters;
    }

    private async Task<PreparedSubmission> BuildPreparedTurnAsync(FrontendTurnSubmission submission, string sessionId, CancellationToken cancellationToken)
    {
        var text = submission.Text;
        var selected = submission.Input?.Context;
        var expandedTemplate = false;
        string? expandedTemplateName = null;
        if (text.AsSpan().TrimStart().StartsWith("/", StringComparison.Ordinal) &&
            _commandExecutor.Plugins is { } templatePlugins)
        {
            var expansion = await templatePlugins.ExpandPromptTemplateInvocationAsync(
                text, sessionId, TryResolveSessionWorkspaceRoot(sessionId), cancellationToken).ConfigureAwait(false);
            if (expansion.Found)
            {
                if (!expansion.Success)
                    throw new FrontendFailureException(
                        FrontendErrors.InvalidRequest,
                        expansion.Error ?? "The prompt template could not be expanded.");
                if (selected is null || selected.Count == 0)
                {
                    var expandedTurn = new AgentTurn([new TextContent(expansion.Text ?? string.Empty)])
                    {
                        AuthoredInput = new AgentAuthoredInput(text, [])
                    };
                    return new PreparedSubmission(expandedTurn, expansion.TemplateName, 0);
                }

                text = expansion.Text ?? string.Empty;
                expandedTemplate = true;
                expandedTemplateName = expansion.TemplateName;
            }
        }

        var attachmentSplit = selected is null
            ? FrontendAttachmentMarkers.Split(text)
            : new FrontendAttachmentMarkers.SplitResult(text, selected.OfType<FrontendObjectContext>()
                .Select(item => new FrontendAttachmentMarkers.Marker(item.Sha256, item.MediaType, item.Name)).ToArray());
        var skillSplit = selected is null
            ? FrontendSkillMarkers.Split(attachmentSplit.Remainder)
            : new FrontendSkillMarkers.SplitResult(text, selected.OfType<FrontendSkillContext>()
                .Select(item => new FrontendSkillMarkers.Marker(item.Name, item.Name)).ToArray());
        var promptSplit = selected is null
            ? FrontendPromptMarkers.Split(skillSplit.Remainder)
            : new FrontendPromptMarkers.SplitResult(text, selected.OfType<FrontendPromptContext>()
                .Select(item => new FrontendPromptMarkers.Marker(item.ServerId, item.Name, item.Name,
                    item.Arguments ?? ImmutableDictionary<string, string>.Empty, false)).ToArray());
        var references = selected?.OfType<FrontendPluginContext>().ToArray() ?? [];
        if (references.Length == 0 && attachmentSplit.Markers.Count == 0 &&
            skillSplit.Markers.Count == 0 &&
            promptSplit.Markers.Count == 0)
            return new PreparedSubmission(
                AgentTurn.FromText(text) with
                {
                    AuthoredInput = selected is not null || expandedTemplate || promptSplit.Remainder == text
                        ? new AgentAuthoredInput(expandedTemplate ? submission.Text : text, [])
                        : null
                },
                expandedTemplateName,
                0);

        var described = new Dictionary<string, AgentObjectDescriptor>(StringComparer.Ordinal);
        foreach (var marker in attachmentSplit.Markers)
        {
            if (described.ContainsKey(marker.Sha256)) continue;
            if (_sessionManager.DescribeObject(marker.Sha256) is not { } descriptor)
                throw new FrontendFailureException(
                    FrontendErrors.NotFound,
                    $"The object referenced by the attachment marker '{marker.Sha256}' is not in the store (pruned or never ingested).");
            described.Add(marker.Sha256, descriptor);
        }

        var contents = ImmutableArray.CreateBuilder<AIContent>();
        if (promptSplit.Remainder.Trim().Length > 0) contents.Add(new TextContent(promptSplit.Remainder));
        foreach (var marker in attachmentSplit.Markers)
        {
            contents.Add(AgentBlobContent.Create(new AgentObjectDescriptor(
                marker.Sha256,
                described[marker.Sha256].Size,
                marker.MediaType,
                marker.Name)));
        }

        var parsedSessionId = AgentSessionId.TryParse(sessionId, out var addressedSession)
            ? addressedSession
            : (AgentSessionId?)null;
        var sessionWorkspaceRoot = parsedSessionId is { } parsedId
            ? _workspaces?.TryResolve(parsedId)?.RootPath
            : null;
        var budgetRemaining = FrontendSkillExpansion.MaximumTurnSkillBytes;
        if (references.Length > 0)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            foreach (var reference in references)
            {
                if (_commandExecutor.Plugins is not { } plugins)
                    throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Select the plugin attachment again.");
                var scoped = plugins.ForWorkspace(sessionWorkspaceRoot);
                var contextProviders = await scoped.ProvidersAsync(ReplExtensionPointName.ContextProvider, deadline.Token)
                    .ConfigureAwait(false);
                if (contextProviders.FirstOrDefault(item => item.Name == reference.Provider) is not { } provider ||
                    plugins.ContextReference(provider, sessionId, reference.Name) != reference.Reference)
                    throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Select the plugin attachment again.");
                JsonElement? reply;
                try
                {
                    reply = await plugins.InvokeProviderAsync(provider,
                        new("resolve", provider.Name, reference.Name, sessionId), deadline.Token, sessionWorkspaceRoot).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Plugin attachment resolution timed out.");
                }
                if (reply is not { } result || PluginHostManager.ProviderField(result, "text", 32_000) is not { Length: > 0 } expanded ||
                    (budgetRemaining -= Encoding.UTF8.GetByteCount(expanded)) < 0)
                    throw new FrontendFailureException(FrontendErrors.InvalidRequest, "Plugin attachment unavailable or too large.");
                contents.Add(new TextContent(expanded));
            }
        }
        var resolvedCatalog = _skillCatalogResolver(parsedSessionId);
        if (resolvedCatalog is { } catalog)
        {
            var skillParts = await FrontendSkillExpansion.ExpandAsync(
                new SkillResourceProvider(catalog),
                skillSplit.Markers,
                cancellationToken).ConfigureAwait(false);
            foreach (var part in skillParts)
            {
                contents.Add(part);
                budgetRemaining -= part is TextContent skillText
                    ? Encoding.UTF8.GetByteCount(skillText.Text)
                    : 0;
            }
        }
        else if (skillSplit.Markers.Count > 0)
        {
            throw new FrontendFailureException(
                FrontendErrors.ConfigurationError,
                "The skill catalog is not available in this host; skill references are unavailable.");
        }

        if (budgetRemaining < 0)
            throw new FrontendFailureException(
                FrontendErrors.SubmissionTooLarge, "Selected context exceeds the expansion limit.");
        if (promptSplit.Markers.Count > 0)
        {
            var promptServers = _promptServersAccessor?.Invoke(TryResolveSessionWorkspaceRoot(sessionId)) ?? [];
            if (promptServers.Count == 0)
            {
                throw new FrontendFailureException(
                    FrontendErrors.ConfigurationError,
                    "No MCP servers are enabled in this host; prompt references are unavailable.");
            }

            var promptParts = await FrontendPromptExpansion.ExpandAsync(
                promptServers,
                promptSplit.Markers,
                budgetRemaining,
                cancellationToken).ConfigureAwait(false);
            foreach (var part in promptParts) contents.Add(part);
        }

        return new PreparedSubmission(
            new AgentTurn(contents.ToImmutable())
            {
                AuthoredInput = selected is null
                    ? null
                    : new AgentAuthoredInput(
                        expandedTemplate ? submission.Text : text,
                        selected.Select(ToAuthoredContext).ToImmutableArray())
            },
            expandedTemplateName,
            attachmentSplit.Markers.Count);
    }

    private static AgentAuthoredContext ToAuthoredContext(FrontendInputContext context) => context switch
    {
        FrontendPluginContext plugin => new AgentAuthoredPlugin(plugin.Provider, plugin.Name, plugin.Reference),
        FrontendSkillContext skill => new AgentAuthoredSkill(skill.Name),
        FrontendPromptContext prompt => new AgentAuthoredPrompt(prompt.ServerId, prompt.Name,
            prompt.Arguments?.ToImmutableDictionary(StringComparer.Ordinal) ?? ImmutableDictionary<string, string>.Empty),
        FrontendObjectContext attachment => new AgentAuthoredObject(attachment.Sha256, attachment.MediaType, attachment.Name),
        _ => throw new InvalidOperationException("Unvalidated frontend context.")
    };

    /// <summary>Fails a run whose stream wiring failed after the run already started:
    /// cooperative cancellation settles it without committing, which releases the
    /// session's single-run gate for the next turn. The budget bounds a wedged
    /// provider, mirroring the run stream's own settlement path.</summary>
    private async Task FailUnwiredRunAsync(IAgentRun run)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            await run.CancelAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The run's own executor releases the gate in its finally regardless; this
            // teardown must not mask the caller's original failure. It must not vanish
            // either: if the gate is not actually released, every retry keeps answering
            // agent_busy and the cause is otherwise invisible.
            _logger.LogWarning(
                exception,
                "Cancelling unwired run {RunId} did not settle; the session's turn gate may stay held.",
                run.Id);
        }

        try
        {
            await run.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Same: disposal observation must not mask the caller's original failure.
            _logger.LogWarning(exception, "Disposing unwired run {RunId} failed.", run.Id);
        }
    }

    /// <summary>Resolves the stream of a run while it is still retained.</summary>
    public bool TryGetRun(string runId, out FrontendRunStream? stream)
    {
        stream = null;
        if (!Guid.TryParseExact(runId, "N", out var parsed)) return false;

        return _registry.TryGet(new AgentRunId(parsed), out stream);
    }

    /// <summary>Gets the session's most recently announced run stream without waiting, so
    /// the turn queue can wait out a direct submission that raced its dequeue.</summary>
    internal bool TryGetLatestRun(AgentSessionId sessionId, out FrontendRunStream? stream)
    {
        return _runStreams.TryGetLatest(sessionId, out stream);
    }

    /// <summary>Resolves the addressed session (live → use, stored → lazy-resume) so the
    /// queue routes share the typed 404 of every other session-addressed route.</summary>
    public void EnsureSessionResolved(string sessionId) => _ = ResolveSession(sessionId);

    /// <summary>Delivers a frontend stdin answer to the pending REPL input request
    /// announced by an <c>input.request</c> frame.</summary>
    public bool TryCompleteInput(string requestId, string value)
    {
        return _presentationRouter.TryCompleteInput(requestId, value);
    }

    /// <inheritdoc />
    public bool TryPublishPresentation(AgentSessionId sessionId, string type, JsonElement data)
    {
        return _runStreams.TryPublishPresentation(sessionId, type, data);
    }

    /// <summary>Cancels a run cooperatively and waits for its termination. A runId that does
    /// not match a retained session run is then resolved against the owning session's live
    /// subagent children (ADR 0030 decision 6): the display-plane tap maps each live child to
    /// the root session that owns it, and the search descends the spawn chain so a nested child
    /// is reachable from that root. A mapped session that is no longer live, or a run that no
    /// live child matches, is the typed not-found answer — never an unhandled exception.</summary>
    public async Task CancelRunAsync(string runId, CancellationToken cancellationToken)
    {
        if (TryGetRun(runId, out var stream) && stream is not null)
        {
            try
            {
                await stream.CancelAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller stopped waiting; the run-side cancellation continues independently.
            }

            return;
        }

        if (!Guid.TryParseExact(runId, "N", out var childRunValue))
            throw new FrontendFailureException(FrontendErrors.NotFound, $"No retained run matches '{runId}'.");
        var childRunId = new AgentRunId(childRunValue);
        var ownerSessionId = _subagentEvents?.TryGetOwnerSession(childRunId, out var mapped) is true
            ? mapped
            : _sessionManager.Id;
        if (ResolveChildRun(ownerSessionId, childRunId) is not { } child)
            throw new FrontendFailureException(FrontendErrors.NotFound, $"No retained run matches '{runId}'.");

        try
        {
            await child.CancelAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller stopped waiting; the child-side cancellation continues independently.
        }
    }

    /// <summary>Resolves one live child run from its root owning session, descending the spawn
    /// chain so nested children are addressable. A session evicted between the tap's mapping and
    /// this request reads as absent rather than faulting the endpoint.</summary>
    private AgentSubagentHost.ChildRecord? ResolveChildRun(AgentSessionId ownerSessionId, AgentRunId childRunId)
    {
        AgentSession? session;
        try
        {
            session = _sessionManager.RuntimeSession(ownerSessionId);
        }
        catch (AgentSessionNotFoundException)
        {
            return null;
        }

        return session?.SubagentHost.FindChildDeep(childRunId);
    }

    /// <summary>Requests cancellation of every retained run so process shutdown does not wait
    /// on a provider stream. The host-lifetime callback is synchronous, so the cancellation
    /// requests are observed by the runs rather than awaited by the caller.</summary>
    internal void BeginShutdown()
    {
        _registry.BeginShutdown();
    }

    /// <summary>
    ///     Waits for the addressed session's next run to serve on its events WebSocket.
    ///     When <paramref name="previous" /> is not that session's latest announced run it
    ///     is returned immediately; otherwise the call blocks for the next announced run.
    /// </summary>
    public async Task<FrontendRunStream> WaitForRunAsync(
        AgentSessionId sessionId,
        FrontendRunStream? previous,
        CancellationToken cancellationToken)
    {
        return await _runStreams.WaitForRunAsync(sessionId, previous, cancellationToken).ConfigureAwait(false);
    }

    private ConversationAdmission ReserveConversationForRun(IAgentSession session)
    {
        var sessionId = session.Id.ToString();
        lock (_viewsGate)
        {
            if (_views.TryGetValue(sessionId, out var existing))
                return new ConversationAdmission(this, sessionId, Reserve(existing));
            _viewlessAdmissions[sessionId] = _viewlessAdmissions.GetValueOrDefault(sessionId) + 1;
            return new ConversationAdmission(this, sessionId, null);
        }
    }

    private sealed class ConversationAdmission(
        FrontendSessionService owner, string sessionId, ConversationReservation? reservation) : IDisposable
    {
        internal ConversationReservation? Reservation { get; } = reservation;

        public void Dispose()
        {
            if (Reservation is { } reserved)
            {
                reserved.Dispose();
                return;
            }
            lock (owner._viewsGate)
            {
                var pending = owner._viewlessAdmissions[sessionId] - 1;
                if (pending == 0) owner._viewlessAdmissions.Remove(sessionId);
                else owner._viewlessAdmissions[sessionId] = pending;
            }
        }
    }

    private static AgentSessionId ParseSessionId(string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "N", out var parsed) || parsed == Guid.Empty)
            throw new FrontendFailureException(FrontendErrors.InvalidRequest, "The session id is not valid.");

        return new AgentSessionId(parsed);
    }

    private void ValidateTurnConfiguration()
    {
        if (_modelProfiles is not null &&
            _modelProfiles.GetModelProfileSelection().Profiles.Count == 0)
            throw new FrontendFailureException(
                FrontendErrors.ConfigurationError,
                "No model profile is configured. Configure a model before submitting an Agent turn.");
    }
}
