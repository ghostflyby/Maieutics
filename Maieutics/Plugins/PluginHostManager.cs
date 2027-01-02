using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Compatibility;
using Maieutics.Configuration;
using Maieutics.Control;
using Maieutics.DenoExecution;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Permissions;
using Maieutics.Plugins.Contributions;
using Maieutics.Processes;
using Maieutics.Providers.Plugins;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using static Maieutics.Plugins.PluginHostConnection;

namespace Maieutics.Plugins;

internal sealed record PluginRegistration(string PluginId, string ExportName, string ExtensionPoint);

internal sealed record PluginHostStatus(
    PluginHostState State,
    int PluginCount,
    int RegistrationCount,
    bool HostProcessRequired,
    bool ControlConnected,
    int PendingApprovals = 0);

/// <summary>One plugin's approval classification (ADR 0037) for status and command
/// rendering. <see cref="Exempt"/> declares nothing privileged; <see cref="Approved"/>
/// matches a persisted record; <see cref="PendingApproval"/> has no matching record;
/// <see cref="BlockedByDependency"/> matches its own record but a transitive dependency
/// does not.</summary>
internal enum PluginApprovalState
{
    Exempt,
    Approved,
    BuiltIn,
    PendingApproval,
    BlockedByDependency
}

/// <summary>The approval view of one discovered plugin: current classification, the
/// requested versus approved declaration fingerprints, and both grant summaries so a
/// renderer can show what changed since the last approval. The approved fingerprint is
/// carried for that renderer even though the current list view renders only the state.</summary>
// ReSharper disable NotAccessedPositionalProperty.Global
internal sealed record PluginApprovalInfo(
    string PluginId,
    string Name,
    PluginApprovalState State,
    string RequestedFingerprint,
    string? ApprovedFingerprint,
    PluginPermissionGrants RequestedGrants,
    PluginPermissionGrants? ApprovedGrants,
    int WorkerCount,
    bool IsBuiltIn = false,
    PluginScope Scope = PluginScope.User,
    string? WorkspaceRoot = null);
internal sealed record PluginDeclarationReview(
    string Id, string Name, PluginApprovalState State, string Fingerprint, string? ApprovedFingerprint,
    PluginDeclarationReviewItem[] Proposed, PluginDeclarationReviewItem[]? Approved);

internal sealed class PluginDeclarationChangedException() : InvalidOperationException(
    "The plugin declaration changed. Refresh the review before approving it.");
// ReSharper restore NotAccessedPositionalProperty.Global

internal enum PluginHostState
{
    NotStarted,
    Starting,
    Ready,
    Stopping,
    Stopped,
    Canceled,
    Failed,
    Exited
}

/// <summary>Executes one catalogued kernel capability on behalf of a plugin worker
/// (ADR 0020 §7.2). The composition root binds this to the script tool registry;
/// the plugin host itself never implements capabilities.</summary>
internal delegate Task<JsonElement> PluginCapabilityExecutor(
    string tool,
    JsonElement arguments,
    CancellationToken cancellationToken);

/// <summary>Receives one plugin UI frame for publication into the session's comm plane
/// (ADR 0038 stage 3); bound by the composition root.</summary>
internal delegate ValueTask PluginUiFrameSink(
    string pluginId,
    PluginUiFramePayload frame,
    string? workspaceRoot,
    CancellationToken cancellationToken);

internal readonly record struct ExtensionCallOutcome(
    bool IsError,
    JsonElement? Value,
    string Code,
    string Message)
{
    public static ExtensionCallOutcome Result(JsonElement? value)
    {
        return new ExtensionCallOutcome(false, value, string.Empty, string.Empty);
    }

    public static ExtensionCallOutcome Error(string code, string message)
    {
        return new ExtensionCallOutcome(true, null, code, message);
    }
}

internal readonly record struct ActorCallOutcome(
    bool IsError,
    string Kind,
    byte[]? ValueGraph,
    string Code,
    string Message)
{
    public static ActorCallOutcome Result(string kind, byte[]? valueGraph)
    {
        return new ActorCallOutcome(false, kind, valueGraph, string.Empty, string.Empty);
    }

    public static ActorCallOutcome Error(string code, string message)
    {
        return new ActorCallOutcome(true, string.Empty, null, code, message);
    }
}

/// <summary>Outcome of a <c>host.repl.derive</c> instruction. <see cref="Spawned"/> means the host
/// reported <c>host.repl.spawned</c> (pid + broker policy registered); <see cref="Failed"/> means
/// the host reported <c>host.repl.deriveFailed</c> before any pid existed.</summary>
internal readonly record struct ReplDeriveOutcome(bool Failed, string Message, int ProcessId)
{
    public static ReplDeriveOutcome Spawned(int processId)
    {
        return new ReplDeriveOutcome(false, string.Empty, processId);
    }

    public static ReplDeriveOutcome DeriveFailed(string message)
    {
        return new ReplDeriveOutcome(true, message, 0);
    }
}

/// <summary>
///     Owns plugin discovery, the plugin host process, its control-channel WebSocket connection, and
///     extension point invocation routing. REPL connections stay in <see cref="ReplControlHost" />;
///     host connections are attached here so the kernel can call into plugin workers without a
///     reverse dependency. The generic host starts and stops this same instance.
/// </summary>
internal sealed partial class PluginHostManager : IAsyncDisposable
{
    internal sealed record PluginViewContext(
        PluginUiFormDefinition? Form,
        string? Fingerprint,
        bool CanInvokeTools,
        CancellationToken HostLifetime);

    private readonly string _pluginDataRoot;
    private readonly string _socketPath;
    private readonly IMcpWorkspaceRootsSource? _workspaceRootsSource;
    private readonly IMcpElicitationPresenter? _elicitationPresenter;
    private readonly IPluginSkillSink? _skillCatalog;
    private readonly WorkspaceRegistry? _workspaceRegistry;
    private readonly VariableTable? _manifestVariables;
    private readonly Func<AgentSessionId, string?>? _sessionWorkspaceRootResolver;
    private readonly ConcurrentDictionary<string, bool> _workspaceContributionsEnabled =
        new(WorkspacePaths.PathComparer);
    private readonly IMaieuticsRuntimeConfiguration? _runtimeConfiguration;
    private readonly IServiceProvider? _services;
    private readonly IProcessSandboxPolicy? _processSandboxPolicy;
    private readonly PluginModelCapabilities? _modelCapabilities;
    private readonly SessionWorkspaceRouter? _workspaceRouter;
    private readonly PermissionPolicyAcquirer? _permissionAcquirer;
    private readonly PluginLockStore? _lockStore;
    private readonly Func<string, JsonElement?>? _settingsResolver;
    private readonly Func<string, bool>? _pluginEnabledResolver;
    private readonly IReadOnlySet<string> _reservedToolNames;
    private readonly Channel<PluginCapabilityInvocation> _capabilityQueue =
        Channel.CreateBounded<PluginCapabilityInvocation>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    public PluginHostManager(
        PluginHostOptions options,
        IPluginsRootPath pluginsRoot,
        IPluginDataRootPath pluginDataRoot,
        IPluginApprovalsPath pluginApprovalsPath,
        PluginLockStore lockStore,
        ITempRootPath tempRoot,
        DenoReplOptions denoOptions,
        PluginHostModule modules,
        ReplControlSessionRegistry sessionRegistry,
        ILogger<PluginHostManager> logger,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        IMaieuticsRuntimeConfiguration runtimeConfiguration,
        PluginManifestVariables manifestVariables,
        SessionWorkspaceRouter workspaces,
        IMcpWorkspaceRootsSource workspaceRootsSource,
        IMcpElicitationPresenter elicitationPresenter,
        DenoPermissionBroker broker,
        IWindowsPipeBootstrap windowsPipeBootstrap,
        IServiceProvider? services = null)
        : this(
            pluginsRoot.PluginsRoot,
            pluginDataRoot.PluginDataRoot,
            options.ControlSocketPath,
            denoOptions,
            modules,
            sessionRegistry,
            logger,
            loggerFactory,
            timeProvider,
            workspaceRootsSource,
            elicitationPresenter,
            broker,
            pluginApprovalsPath.PluginApprovalsPath,
            workspaces.SkillCatalogs,
            manifestVariables.Table,
            options.IncludeBuiltInPlugins,
            windowsPipeBootstrap,
            runtimeConfiguration,
            sessionWorkspaceRootResolver: workspaces.TryGetWorkspaceRoot,
            workspaceRegistry: workspaces.Registry,
            services: services,
            workspaceRouter: workspaces,
            permissionAcquirer: services?.GetService(typeof(PermissionPolicyAcquirer)) as PermissionPolicyAcquirer,
            lockStore: lockStore,
            tempRoot: tempRoot)
    {
    }

    internal PluginHostManager(
        string pluginsRoot,
        string pluginDataRoot,
        string socketPath,
        DenoReplOptions denoOptions,
        PluginHostModule modules,
        ReplControlSessionRegistry sessionRegistry,
        ILogger<PluginHostManager> logger,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        IMcpWorkspaceRootsSource? workspaceRootsSource = null,
        IMcpElicitationPresenter? elicitationPresenter = null,
        DenoPermissionBroker? broker = null,
        string? pluginApprovalsPath = null,
        IPluginSkillSink? skillCatalog = null,
        VariableTable? manifestVariables = null,
        bool includeBuiltInPlugins = false,
        IWindowsPipeBootstrap? windowsPipeBootstrap = null,
        IMaieuticsRuntimeConfiguration? runtimeConfiguration = null,
        IReadOnlySet<string>? reservedToolNames = null,
        Func<string, JsonElement?>? settingsResolver = null,
        Func<string, bool>? pluginEnabledResolver = null,
        Func<AgentSessionId, string?>? sessionWorkspaceRootResolver = null,
        WorkspaceRegistry? workspaceRegistry = null,
        PluginHostOverlayConfig? overlay = null,
        IServiceProvider? services = null,
        IProcessSandboxPolicy? processSandboxPolicy = null,
        PluginModelCapabilities? modelCapabilities = null,
        SessionWorkspaceRouter? workspaceRouter = null,
        PermissionPolicyAcquirer? permissionAcquirer = null,
        string? lockFilePath = null,
        PluginLockStore? lockStore = null,
        ITempRootPath? tempRoot = null)
    {
        _tempRoot = tempRoot;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _modules = modules;
        _denoOptions = denoOptions;
        _pluginsRoot = pluginsRoot;
        _pluginApprovalsPath = pluginApprovalsPath;
        _includeBuiltInPlugins = includeBuiltInPlugins;
        _windowsPipeBootstrap = windowsPipeBootstrap;
        _overlayWorkspaceRoot = overlay is not null && !string.IsNullOrWhiteSpace(overlay.WorkspaceRoot)
            ? WorkspacePaths.Normalize(overlay.WorkspaceRoot)
            : null;
        _overlayWorkspacePluginsRoot = overlay?.WorkspacePluginsRoot;
        _workspacePluginDataRoot = overlay?.WorkspacePluginDataRoot;
        _overlayGlobalGeneration = overlay?.ParentGlobalGeneration ?? 0;
        _capabilityWriter = overlay?.CapabilityWriter ?? _capabilityQueue.Writer;
        _parentEnablementCheck = overlay?.ParentEnablementCheck;
        _parentApprovalChanged = overlay?.ParentApprovalChanged;
        _parentEpochChanged = overlay?.OnEpochChanged;
        _onWorkspacePluginsEmptied = overlay?.OnWorkspacePluginsEmptied;
        _runtimeConfiguration = runtimeConfiguration;
        _services = services;
        _processSandboxPolicy = processSandboxPolicy;
        _modelCapabilities = modelCapabilities;
        _workspaceRouter = workspaceRouter;
        _permissionAcquirer = permissionAcquirer;
        _lockStore = lockStore ?? (string.IsNullOrWhiteSpace(lockFilePath) ? null : new PluginLockStore(lockFilePath, timeProvider));
        _discovery = new PluginDiscovery(pluginsRoot, denoOptions.Executable, modules, includeBuiltInPlugins,
            manifestVariables, logger, _overlayWorkspaceRoot, _overlayWorkspacePluginsRoot,
            () => _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions());
        _windowsPipeName = windowsPipeBootstrap?.PipeName;
        _sessionRegistry = sessionRegistry;
        _broker = broker;
        _timeProvider = timeProvider;
        _settingsResolver = settingsResolver;
        _pluginEnabledResolver = pluginEnabledResolver;
        _sessionWorkspaceRootResolver = sessionWorkspaceRootResolver;
        _workspaceRegistry = workspaceRegistry;
        _reservedToolNames = reservedToolNames is not null
            ? reservedToolNames.ToHashSet(StringComparer.Ordinal)
            : BuiltInToolClassifications.ReservedToolNames;
        _connection = new PluginHostConnection(_logger);
        _connection.SetRelayFrameHandler(HandleRelayBinaryFrame);
        _contributions = new ContributionCoordinator(_logger);
        _invocations = new ContributionCoordinator.Invocations(_contributions, _gate,
            id => IsContributionsEnabledCore(_overlayWorkspaceRoot) && !_lifetime.IsCancellationRequested && IsPluginActiveLock(id),
            () => _connection.WhenConnected, InvokeExtensionPointAsync);
        _approvals = new PluginApprovalCoordinator(_gate, _reconcile, _descriptors, pluginDataRoot,
            pluginApprovalsPath, _timeProvider, _logger, NotifyApprovalSnapshotChangedLock,
            blocked => ApplyApprovalSnapshotAsync(blocked));
        _pluginDataRoot = pluginDataRoot;
        _socketPath = socketPath;
        _workspaceRootsSource = workspaceRootsSource;
        _elicitationPresenter = elicitationPresenter;
        _skillCatalog = skillCatalog;
        if (_overlayWorkspaceRoot is null)
            _skillCatalog?.AttachEnablementSource(IsContributionsEnabledCore);
        _manifestVariables = manifestVariables;
        _watcher = new PluginWatcherReloadCoordinator(_gate, _lifecycleGate, pluginsRoot, _manifestVariables,
            _timeProvider, _logger, _approvals, _descriptors, _discovery.RegistryChanged, ReloadChangedPluginAsync,
            () => _stopping is not null || _externallyStopped, EnsureStoppedAsync, StartNextGenerationLock,
            _overlayWorkspaceRoot, _overlayWorkspacePluginsRoot,
            _overlayWorkspaceRoot is null ? ReloadAllOverlayApprovalsAsync : null,
            () => _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions());
        if (_workspaceRegistry is not null)
            _workspaceRegistry.WorkspacesChanged += OnWorkspacesChanged;
    }

    private void OnWorkspacesChanged()
    {
        PruneRemovedWorkspaceOverlays();
        if (_workspaceRegistry is null) return;
        var roots = _workspaceRegistry.ListKnownRoots();
        Volatile.Read(ref _dynamicMcpCoordinator)?.PruneMissingWorkspaces(roots);
        lock (_gate)
        {
            foreach (var workspaces in _publishedPermissions.Values)
                foreach (var removed in workspaces.Keys.Except(roots, WorkspacePaths.PathComparer).ToArray())
                    workspaces.Remove(removed);
            foreach (var removed in _permissionResets.Keys.Except(roots, WorkspacePaths.PathComparer).ToArray())
                _permissionResets.Remove(removed);
        }
    }

    internal ChannelReader<PluginCapabilityInvocation> CapabilityInvocations => _capabilityQueue.Reader;

    internal event Action<string?, IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)>>? ApprovalSnapshotChanged;

    private void NotifyApprovalSnapshotChangedLock()
    {
        var snapshot = _approvals.SnapshotLock();
        InvalidateRelaysForApprovalSnapshot(snapshot);
        ApprovalSnapshotChanged?.Invoke(_overlayWorkspaceRoot, snapshot);
        _parentApprovalChanged?.Invoke(_overlayWorkspaceRoot, snapshot);
    }

    internal int? PublishPluginSkills(string pluginId, IReadOnlyList<SkillDescriptor> skills) =>
        _skillsDelivery?.Publish(pluginId, skills);

    internal Task<bool> SendCapabilityReplyAsync(
        WebSocket socket,
        ReplEnvelope envelope,
        CancellationToken cancellationToken) =>
        _connection.PushAsync(socket, envelope, cancellationToken);

    private PluginViewContext? GetOwnViewContext(string pluginId, string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot ?? _overlayWorkspaceRoot) || _lifetime.IsCancellationRequested)
                return null;
            var state = _approvals.StateLock(pluginId);
            if (state is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn)) return null;
            var form = PublishedDescriptorsLock().FirstOrDefault(item => item.Id == pluginId)?.UiForm;
            var fingerprint = _approvals.FingerprintLock(pluginId);
            var canInvokeTools = IsPluginActiveLock(pluginId) &&
                                 _capabilityGrants.TryGetValue(pluginId, out var grants) &&
                                 grants.Contains(ReplCapabilityName.ToolsInvoke);
            return new PluginViewContext(form, fingerprint, canInvokeTools, _lifetime.Token);
        }
    }

    private PluginUiFormDefinition? GetOwnUiFormTemplate(string pluginId, string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot ?? _overlayWorkspaceRoot)) return null;
        lock (_gate)
        {
            return _approvals.StateLock(pluginId) is PluginApprovalState.Approved or PluginApprovalState.BuiltIn
                ? PublishedDescriptorsLock().FirstOrDefault(item => item.Id == pluginId)?.UiForm
                : null;
        }
    }

    internal static IReadOnlySet<string> IdeQueryToolNames => PluginCapabilityDispatcher.IdeQueryToolNames;

    /// <summary>Idle grace before an unreferenced worker is reclaimed
    /// (ADR 0035); MAIEUTICS_PLUGIN_IDLE_GRACE_MS overrides (milliseconds).</summary>
    private static int ReadIdleGraceMs()
    {
        var raw = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_IDLE_GRACE_MS");
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 30_000;
    }

    /// <summary>The synthetic export name given to manifest-declared extension entries.
    /// They have no worker export; discovery reads the kernel-parsed manifest snapshot
    /// directly instead of performing a host invoke.</summary>
    internal const string ManifestExportName = "maieutics.json";

    internal static TimeSpan PluginReloadDebounce => PluginWatcherReloadCoordinator.PluginReloadDebounce;

    private readonly DenoReplOptions _denoOptions;
    private readonly PluginDiscovery _discovery;
    private readonly string? _windowsPipeName;
    private readonly List<PluginDescriptor> _descriptors = [];
    private readonly Dictionary<string, PluginDescriptor> _descriptorsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _overlaidUserRoots = new(StringComparer.Ordinal);

    private PluginDescriptor? TryGetDescriptorLock(string pluginId) =>
        _descriptorsById.GetValueOrDefault(pluginId);
    private PluginHttpGatewayPayload? _httpGateway;
    private readonly Lock _gate = new();
    private readonly Lock _lifecycleGate = new();

    // Restartable lifecycle state: a plugin-set change tears the host process down and starts a
    // fresh one, so these are replaced per generation instead of being readonly-once.
    private CancellationTokenSource _lifetime = new();

    private TaskCompletionSource _readiness =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource _initialRegistryApplied =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly PluginWatcherReloadCoordinator _watcher;

    /// <summary>Set only by an EXTERNAL stop (DisposeAsync / StopAsync), never by the restart
    /// machinery's own teardown. A restart's lifecycle reset checks this under the same lock:
    /// when an external stop raced the restart, the reset stays stopped instead of
    /// resurrecting the manager with a fresh generation. (The restart's own
    /// EnsureStoppedAsync call must not set this — that would make every restart abort.)</summary>
    private bool _externallyStopped;

    private readonly PluginHostConnection _connection;

    private readonly ILogger<PluginHostManager> _logger;

    private readonly ILoggerFactory _loggerFactory;

    private readonly PluginHostModule _modules;

    /// <summary>Resolves whether one loaded plugin declared content observation in its
    /// inspections section (ADR 0032): a post-invoke hook on a plugin without the declaration
    /// fires without the result payload. Unknown plugin ids report false.</summary>
    internal bool DeliversContent(string pluginId)
    {
        lock (_gate)
        {
            return _descriptors.Any(descriptor =>
                descriptor.Id == pluginId && descriptor.ContentAccess.CanReadToolContent &&
                IsPluginActiveLock(descriptor.Id));
        }
    }

    private readonly Dictionary<string, IReadOnlyList<string>> _capabilityGrants =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginSsrFragmentGrant> _ssrFragmentGrants =
        new(StringComparer.Ordinal);

    /// <summary>Dependency-topological plugin id order from the last discovery
    /// (ADR 0034): the chain order for MCP adjusters.</summary>
    private IReadOnlyList<string> _pluginOrder = [];
    private readonly ContributionCoordinator _contributions;
    private readonly ContributionCoordinator.Invocations _invocations;

    /// <summary>The MCP kind's RegistryWide delivery: it filters the frame snapshot to
    /// McpDiscover and republishes through <see cref="_dynamicMcpCoordinator"/>.</summary>
    private McpContributionDelivery? _mcpDelivery;

    /// <summary>The skills kind's PerPlugin delivery: the former reconcile pass, owning
    /// the contribution slot table that replaced the four skill dictionaries.</summary>
    private SkillsContributionDelivery? _skillsDelivery;

    /// <summary>The model-callable plugin tool surface: describes <c>Tool</c> exports and
    /// republishes immutable declarations for run-profile acquisition. Created per host
    /// generation (describe passes die with the host they address).</summary>
    private PluginToolCoordinator? _toolCoordinator;

    private readonly PluginApprovalCoordinator _approvals;
    private volatile bool _contributionsEnabled = true;

    /// <summary>Single-flight for approval reconciles (approve, revoke, and the approval
    /// branch of watcher reloads): each pass spans state mutation, frame construction,
    /// and frame delivery, so two passes can never interleave their sends and leave the
    /// host's worker set contradicting the kernel's approval state. Approval states are
    /// mutated only while this is held.</summary>
    private readonly SemaphoreSlim _reconcile = new(1, 1);

    internal Task ApprovalsChanged => _approvals.ApprovalsChanged;

    /// <summary>Pids of the REPL processes the attached plugin host derived, keyed by pid to the
    /// session id the host reported. Used to release the pid-scoped registrations (session identity
    /// + broker policy) when the host disconnects without reporting <c>host.repl.exited</c> (a
    /// crashed or killed host never drains its children's registrations; ADR 0020 follow-up).</summary>
    private readonly ConcurrentDictionary<int, string> _hostReplSessions = new();

    internal Task ReloadApplied => _watcher.ReloadApplied;
    internal Task WatcherDebounceRegistered => _watcher.WatcherDebounceRegistered;

    internal Task HostConnectionReleased => _connection.HostConnectionReleased;
    internal Task HostConnectionAttached => _connection.HostConnectionAttached;

    /// <summary>
    ///     Publishes the latest registry snapshot produced by the plugin host so tests can wait for a
    ///     registration without polling. Completed when the manager is disposed. Bounded and
    ///     drop-oldest so an unconsumed production stream retains only the newest snapshot.
    /// </summary>
    internal Channel<PluginRegistration[]> RegistryChanges = Channel.CreateBounded<PluginRegistration[]>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    /// <summary>Internal test observability: completed when a host restart replaced
    /// <see cref="RegistryChanges"/> with the fresh generation's channel. Completion and
    /// <see cref="RegistryChangesReplaced"/>'s per-read swap share the gate, so a reader
    /// either observes the completed task or hands the completer the fresh source; a
    /// completed task is replaced on the next read. A waiter parked on the superseded
    /// channel's frames must re-capture on this signal — the replaced channel never
    /// produces another frame.</summary>
    private TaskCompletionSource _registryChangesReplaced = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Internal test observability: completes when the registry channel was replaced
    /// by a host restart (see the field above). A completed replacement is handed back once
    /// and a fresh source installed in the same locked section, because a waiter can capture
    /// the superseded channel just before the swap and read this signal just after the
    /// completion: dropping that edge would park it on a channel that never produces frames
    /// again.</summary>
    internal Task RegistryChangesReplaced
    {
        get
        {
            lock (_gate)
            {
                Task replaced = _registryChangesReplaced.Task;
                if (replaced.IsCompleted)
                    _registryChangesReplaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return replaced;
            }
        }
    }

    private readonly ReplControlSessionRegistry _sessionRegistry;

    private readonly DenoPermissionBroker? _broker;

    private readonly TimeProvider _timeProvider;
    private string? _configPath;

    /// <summary>
    ///     Effective REPL policies keyed by session id, registered by the kernel before the host
    ///     derives a REPL for that session (ADR 0020 decision 1). The permission broker resolves
    ///     every Deno permission check the REPL child makes against the policy registered for its
    ///     pid; the host is only the enforcement point, never the authority. The kernel pre-caches
    ///     the policy at session start (<see cref="DenoReplPolicyCache.PrepareAsync"/>), so a
    ///     spawned report registers the real policy; a session with no cached policy degrades to
    ///     <see cref="EffectivePolicy.Default"/> explicitly with a warning — the fallback is a
    ///     deliberate choice, never a silent one.
    /// </summary>
    private readonly ConcurrentDictionary<string, EffectivePolicy> _replPolicies = new(StringComparer.Ordinal);

    /// <summary>The launch policy of each stdio MCP server child, keyed by server id: the
    /// declaring plugin's process-launch scope, captured when its servers are discovered so
    /// the generation factory renders it before the child is spawned (AGENTS.md invariant 19).
    /// Discovery always precedes generation creation for a definition, so the entry exists by
    /// launch time; a definition without one launches unrestricted, the same default the run
    /// gate applies everywhere.</summary>
    private readonly ConcurrentDictionary<McpGenerationKey, EffectivePolicy> _mcpServerPolicies = new();

    private PluginMcpCoordinator? _dynamicMcpCoordinator;
    private McpAdjustmentChain? _adjustmentChain;
    private PluginHostProcess? _process;
    private Task _processExitObservation = Task.CompletedTask;
    private Task? _starting;
    private Task? _stopping;
    private string HostId { get; } = $"host-{Guid.NewGuid():N}"[..12];

    public async ValueTask DisposeAsync()
    {
        if (_workspaceRegistry is not null)
            _workspaceRegistry.WorkspacesChanged -= OnWorkspacesChanged;
        Task stop;
        Task? inFlightRestart;
        Task? inFlightStartup;
        lock (_lifecycleGate)
        {
            _externallyStopped = true;
            inFlightRestart = _watcher.Restart;
            inFlightStartup = _starting;
            stop = EnsureStoppedAsync();
        }

        await stop.ConfigureAwait(false);
        // A restart in flight is part of this stop: observing it here keeps the stop from
        // returning while lifecycle state could still be reset or a fresh host generation
        // started behind the caller's back.
        await ObserveInFlightRestartAsync(inFlightRestart, inFlightStartup).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_stopping is not null, this);
            return _starting ??= StartCoreAsync(cancellationToken);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stop;
        Task? inFlightRestart;
        Task? inFlightStartup;
        lock (_lifecycleGate)
        {
            _externallyStopped = true;
            inFlightRestart = _watcher.Restart;
            inFlightStartup = _starting;
            stop = EnsureStoppedAsync();
        }

        // Stop must run to completion even if the caller's token cancels: an
        // aborted stop would leave the host process and watcher behind, and
        // Host.StopAsync treats a thrown TaskCanceledException as a fatal
        // hosted-service failure. The cancellation only bounds the wait here;
        // EnsureStoppedAsync itself is cancellation-free.
        try
        {
            await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await stop.ConfigureAwait(false);
        }

        await ObserveInFlightRestartAsync(inFlightRestart, inFlightStartup).ConfigureAwait(false);
    }

    internal bool IsReady
    {
        get
        {
            lock (_lifecycleGate) return _readiness.Task.IsCompletedSuccessfully;
        }
    }

    internal Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        Task readiness;
        lock (_lifecycleGate) readiness = _readiness.Task;
        return readiness.WaitAsync(cancellationToken);
    }

    internal Task WaitForInitialRegistryAsync(CancellationToken cancellationToken)
    {
        Task wait;
        lock (_lifecycleGate)
        {
            if (_starting is null) return Task.CompletedTask;
            wait = _initialRegistryApplied.Task;
        }
        return wait.WaitAsync(cancellationToken);
    }

    private void CompleteInitialRegistryApplied()
    {
        TaskCompletionSource initialRegistry;
        lock (_lifecycleGate) initialRegistry = _initialRegistryApplied;
        initialRegistry.TrySetResult();
    }

    /// <summary>The export name serving <c>UiEvent</c> for a plugin (ADR 0038 stage 3):
    /// the kernel routes frontend uplink for the plugin's models there via
    /// <see cref="InvokeExtensionPointAsync" />. Null when the plugin registers none.</summary>
    internal string? FindUiEventExport(string pluginId)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(_overlayWorkspaceRoot)) return null;
            return _contributions.ExportsFor(ReplExtensionPointName.UiEvent).Select(item => item.Registration)
                .FirstOrDefault(registration =>
                    registration.PluginId == pluginId)
                ?.ExportName;
        }
    }

    /// <summary>The interpreted `ui` data-entry form of one plugin (ADR 0038 stage 3):
    /// the template a consumer (the `GET /v1/plugins` surface, stage 4) can publish on
    /// demand. Null when the plugin declares no ui entry. Approval does not gate the
    /// template itself — publishing does, through the same sink the live lane uses.</summary>
    /// <summary>One plugin's frontend-facing entry for the plugins surface (ADR 0038
    /// stage 4): identity, approval classification, the declarative form template, and
    /// the gateway page mount when the plugin serves HTTP UI.</summary>
    internal sealed record PluginSurfaceInfo(
        string Id,
        string Name,
        PluginApprovalState ApprovalState,
        PluginUiFormDefinition? Form,
        string? PageUrl);

    internal sealed record PluginSsrFragmentSource(
        string Name,
        string Source,
        string Fingerprint,
        string? RequesterExportName,
        string[] Targets,
        IReadOnlyDictionary<string, long> Lifecycles);

    internal sealed record PluginSsrFragmentGrant(
        string Token,
        string RenderId,
        string PluginId,
        string FragmentName,
        string Source,
        string Fingerprint,
        string? RequesterExportName,
        string[] Targets,
        IReadOnlyDictionary<string, long> Lifecycles,
        DateTimeOffset ExpiresAt);

    /// <summary>Reads one declared SSR module for an approved, enabled plugin. Returns null
    /// for unknown names, unapproved plugins, non-file entries, and oversized sources.</summary>
    internal Task<PluginSsrFragmentSource?> GetSsrFragmentAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken) =>
        ForWorkspace(null).GetSsrFragmentAsync(pluginId, fragmentName, cancellationToken);

    private async Task<PluginSsrFragmentSource?> GetOwnSsrFragmentAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken)
    {
        if (!IsContributionsEnabledCore(_overlayWorkspaceRoot)) return null;
        PluginDescriptor? descriptor;
        PluginApprovalState state;
        string? fingerprint;
        string[] targets;
        Dictionary<string, long> lifecycles;
        string? requesterExportName;
        lock (_gate)
        {
            descriptor = TryGetDescriptorLock(pluginId);
            state = _approvals.StateLock(pluginId);
            fingerprint = _approvals.FingerprintLock(pluginId);
            targets = descriptor is null ? [] : SsrFragmentTargetsLock(descriptor);
            lifecycles = descriptor is null
                ? new Dictionary<string, long>(StringComparer.Ordinal)
                : SsrFragmentLifecyclesLock(descriptor);
            requesterExportName = descriptor is null ? null : ActorRequesterExportName(descriptor);
        }
        if (descriptor is null || state is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn) ||
            fingerprint is null)
            return null;
        var fragment = descriptor.SsrFragments.FirstOrDefault(candidate => candidate.Name == fragmentName);
        if (fragment is null) return null;
        try
        {
            var uri = new Uri(fragment.EntryUrl, UriKind.Absolute);
            if (!uri.IsFile) return null;
            var information = new FileInfo(uri.LocalPath);
            if (!information.Exists || information.Length > 512_000) return null;
            var source = await File.ReadAllTextAsync(uri.LocalPath, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                var current = TryGetDescriptorLock(pluginId);
                if (current is null || !ReferenceEquals(current, descriptor) ||
                    !LifecycleStillCurrentLock(lifecycles) ||
                    state != _approvals.StateLock(pluginId) ||
                    !string.Equals(_approvals.FingerprintLock(pluginId), fingerprint, StringComparison.Ordinal))
                    return null;
            }
            return new PluginSsrFragmentSource(
                fragment.Name, source, fingerprint, requesterExportName, targets, lifecycles);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or UriFormatException)
        {
            return null;
        }
    }

    private string[] SsrFragmentTargetsLock(PluginDescriptor descriptor)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        static void Add(PluginDescriptor candidate, HashSet<string> targets)
        {
            foreach (var worker in candidate.Workers)
                targets.Add($"{candidate.Name}/{worker.ExportName}");
        }
        Add(descriptor, targets);
        var dependencies = descriptor.Dependencies.ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in _descriptors)
        {
            if (dependencies.Contains(candidate.Id) && IsPluginActiveLock(candidate))
                Add(candidate, targets);
        }
        return [.. targets.Order(StringComparer.Ordinal)];
    }

    private static string? ActorRequesterExportName(PluginDescriptor descriptor) =>
        descriptor.ActorRequester ?? (descriptor.Workers.Count == 1 ? descriptor.Workers[0].ExportName : null);

    private Dictionary<string, long> SsrFragmentLifecyclesLock(PluginDescriptor descriptor)
    {
        var lifecycles = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [descriptor.Id] = PluginLifecycleLock(descriptor.Id),
        };
        var dependencies = descriptor.Dependencies.ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in _descriptors)
        {
            if (dependencies.Contains(candidate.Id) && IsPluginActiveLock(candidate))
                lifecycles[candidate.Id] = PluginLifecycleLock(candidate.Id);
        }
        return lifecycles;
    }

    /// <summary>Issues one kernel-owned, short-lived grant for an approved SSR fragment.</summary>
    internal Task<PluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken) =>
        ForWorkspace(null).AcquireSsrFragmentGrantAsync(pluginId, fragmentName, cancellationToken);

    private async Task<PluginSsrFragmentGrant?> AcquireOwnSsrFragmentGrantAsync(
        string pluginId,
        string fragmentName,
        CancellationToken cancellationToken)
    {
        var source = await GetOwnSsrFragmentAsync(pluginId, fragmentName, cancellationToken)
            .ConfigureAwait(false);
        if (source is null) return null;
        var now = _timeProvider.GetUtcNow();
        foreach (var existing in _ssrFragmentGrants)
        {
            if (existing.Value.ExpiresAt <= now)
                _ssrFragmentGrants.TryRemove(existing.Key, out _);
        }
        while (true)
        {
            var grant = new PluginSsrFragmentGrant(
                Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                pluginId,
                fragmentName,
                source.Source,
                source.Fingerprint,
                source.RequesterExportName,
                source.Targets,
                source.Lifecycles,
                now.AddMinutes(2));
            if (_ssrFragmentGrants.TryAdd(grant.Token, grant)) return grant;
        }
    }

    internal void RevokeSsrFragmentGrant(string token)
    {
        TryRevokeOwnSsrFragmentGrant(token);
        foreach (var overlay in SnapshotOverlayHosts())
            overlay.TryRevokeOwnSsrFragmentGrant(token);
    }

    private void TryRevokeOwnSsrFragmentGrant(string token) =>
        _ssrFragmentGrants.TryRemove(token, out _);

    private bool TryValidateSsrFragmentGrant(
        string token,
        string renderId,
        string routePluginId,
        out PluginSsrFragmentGrant? grant)
    {
        grant = null;
        if (!_ssrFragmentGrants.TryGetValue(token, out var found)) return false;
        if (!string.Equals(found.RenderId, renderId, StringComparison.Ordinal)) return false;
        if (found.ExpiresAt <= _timeProvider.GetUtcNow() ||
            !string.Equals(found.PluginId, routePluginId, StringComparison.Ordinal))
        {
            _ssrFragmentGrants.TryRemove(token, out _);
            return false;
        }
        bool valid;
        lock (_gate)
        {
            var descriptor = TryGetDescriptorLock(routePluginId);
            valid = IsContributionsEnabledLock(_overlayWorkspaceRoot) && descriptor is not null &&
                IsPluginActiveLock(descriptor) &&
                LifecycleStillCurrentLock(found.Lifecycles) &&
                descriptor.SsrFragments.Any(fragment => fragment.Name == found.FragmentName) &&
                string.Equals(_approvals.FingerprintLock(routePluginId), found.Fingerprint,
                    StringComparison.Ordinal);
        }
        if (!valid)
        {
            _ssrFragmentGrants.TryRemove(token, out _);
            return false;
        }
        grant = found;
        return true;
    }

    /// <summary>Performs one Actor value call through a worker of the requesting plugin,
    /// with native binary values carried by the binary Actor frame.</summary>
    internal Task<ActorCallOutcome> InvokeActorAsync(
        string grantToken,
        string renderId,
        string routePluginId,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        CancellationToken cancellationToken) =>
        ForWorkspace(null).InvokeActorAsync(
            grantToken, renderId, routePluginId, specifier, actor, method, argumentCount, argumentsGraph,
            cancellationToken);

    private async Task<ActorCallOutcome> InvokeOwnActorAsync(
        string grantToken,
        string renderId,
        string routePluginId,
        string specifier,
        string actor,
        string method,
        int argumentCount,
        byte[] argumentsGraph,
        CancellationToken cancellationToken)
    {
        if (!TryValidateSsrFragmentGrant(grantToken, renderId, routePluginId, out var grant) || grant is null)
            return ActorCallOutcome.Error("actor_grant_invalid", "Actor access grant is unavailable.");
        if (specifier.Length is 0 or > 512 || actor.Length is 0 or > 128 || method.Length is 0 or > 128 ||
            argumentCount is < 0 or > 64 ||
            argumentsGraph.Length > ActorWireProtocol.MaximumValueGraphBytes)
            return ActorCallOutcome.Error("invalid_actor_call", "Invalid actor call.");
        if (!grant.Targets.Contains(specifier, StringComparer.Ordinal))
            return ActorCallOutcome.Error("actor_forbidden", "The Actor target is not permitted by this grant.");
        if (grant.RequesterExportName is not { Length: > 0 } workerExportName)
            return ActorCallOutcome.Error("actor_unavailable", "The requesting plugin has no actor-capable worker.");

        var callId = Guid.NewGuid().ToString("N");
        var outcome = await _connection.InvokeActorAsync(
            grant.PluginId,
            workerExportName,
            specifier,
            actor,
            method,
            argumentCount,
            argumentsGraph,
            callId,
            cancellationToken,
            _lifetime).ConfigureAwait(false);
        if (outcome.IsError) return outcome;
        if (!TryValidateSsrFragmentGrant(grantToken, renderId, routePluginId, out _))
            return ActorCallOutcome.Error("actor_grant_invalid", "Actor access grant is unavailable.");
        return outcome;
    }

    /// <summary>Returns the single workspace-scoped facade binding all plugin snapshots, hooks,
    /// approvals, surfaces, SSR/Actor calls, and dynamic MCP queries to <paramref name="workspaceRoot" />.</summary>
    internal WorkspaceView ForWorkspace(string? workspaceRoot) => new(this, workspaceRoot);

    private bool IsPluginEndpointAccessibleCore(string pluginId, string? callerWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return false;
        PluginDescriptor? descriptor;
        lock (_gate)
        {
            descriptor = TryGetDescriptorLock(pluginId);
        }

        if (descriptor is null) return false;
        var effectiveWorkspace = callerWorkspaceRoot ?? _overlayWorkspaceRoot;
        return IsContributionsEnabledCore(effectiveWorkspace) &&
               descriptor.Scope.IsVisibleToWorkspace(descriptor.WorkspaceRoot, effectiveWorkspace);
    }

    private PluginSurfaceInfo? TryGetPluginSurfaceCore(
        PluginHttpGatewayPayload? gateway,
        string pluginId,
        string? callerWorkspaceRoot)
    {
        if (!IsPluginEndpointAccessibleCore(pluginId, callerWorkspaceRoot)) return null;
        PluginDescriptor? descriptor;
        PluginApprovalState state;
        lock (_gate)
        {
            descriptor = TryGetDescriptorLock(pluginId);
            if (descriptor is null) return null;
            state = _approvals.StateLock(descriptor.Id);
        }

        return BuildPluginSurface(gateway, descriptor, state);
    }

    private IReadOnlyList<PluginApprovalInfo> ListPluginApprovalsCore(string? workspaceRoot)
    {
        return ListPluginApprovals()
            .Where(plugin => plugin.Scope.IsVisibleToWorkspace(plugin.WorkspaceRoot, workspaceRoot))
            .ToArray();
    }

    /// <summary>Snapshots every discovered host-wide plugin's surface entry.</summary>
    internal IReadOnlyList<PluginSurfaceInfo> GetPluginSurfaces(PluginHttpGatewayPayload? gateway) =>
        ForWorkspace(null).GetPluginSurfaces(gateway);

    private IReadOnlyList<PluginSurfaceInfo> GetPluginSurfacesCore(
        PluginHttpGatewayPayload? gateway,
        string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        PluginDescriptor[] snapshot;
        PluginApprovalState[] surfaceStates;
        lock (_gate)
        {
            snapshot = _descriptors
                .Where(descriptor => IsDescriptorScopedToWorkspace(descriptor, workspaceRoot))
                .ToArray();
            surfaceStates = snapshot.Select(descriptor =>
                _approvals.StateLock(descriptor.Id)).ToArray();
        }

        var surfaces = new List<PluginSurfaceInfo>(snapshot.Length);
        for (var index = 0; index < snapshot.Length; index++)
            surfaces.Add(BuildPluginSurface(gateway, snapshot[index], surfaceStates[index]));

        return surfaces;
    }

    private static PluginSurfaceInfo BuildPluginSurface(
        PluginHttpGatewayPayload? gateway,
        PluginDescriptor descriptor,
        PluginApprovalState state)
    {
        var mount = gateway?.Mounts.FirstOrDefault(candidate => candidate.PluginId == descriptor.Id && candidate.Live);
        string? pageUrl = null;
        if (state is PluginApprovalState.Approved or PluginApprovalState.BuiltIn &&
            gateway is not null && mount?.AccessToken is { Length: > 0 } accessToken &&
            descriptor.UiForm?.Error is null)
        {
            pageUrl = $"http://{gateway.Hostname}:{gateway.Port}/{accessToken}/plugins/{Uri.EscapeDataString(descriptor.Id)}/";
        }

        return new PluginSurfaceInfo(
            descriptor.Id,
            descriptor.Name,
            state,
            descriptor.UiForm,
            pageUrl);
    }

    /// <summary>The live gateway descriptor (address, entrance token, mounts), or null
    /// when the connected host reported none. Token handling is the caller's duty.</summary>
    internal PluginHttpGatewayPayload? GetHttpGateway() => ForWorkspace(null).GetHttpGateway();

    private PluginHttpGatewayPayload? GetOwnHttpGateway(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot ?? _overlayWorkspaceRoot)) return null;
        lock (_gate)
        {
            return _httpGateway;
        }
    }

    internal PluginHostStatus GetStatus() => ForWorkspace(null).GetStatus();

    private PluginHostStatus GetStatusCore(string? workspaceRoot)
    {
        Task? startup;
        Task? shutdown;
        PluginHostProcess? hostProcess;
        lock (_lifecycleGate)
        {
            startup = _starting;
            shutdown = _stopping;
            hostProcess = _process;
        }

        int pluginCount;
        int registrationCount;
        bool controlConnected;
        int pendingApprovals;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot))
            {
                pluginCount = 0;
                registrationCount = 0;
                pendingApprovals = 0;
            }
            else
            {
                var visibleIds = _descriptors
                    .Where(descriptor => IsDescriptorScopedToWorkspace(descriptor, workspaceRoot))
                    .Select(static descriptor => descriptor.Id)
                    .ToHashSet(StringComparer.Ordinal);
                pluginCount = visibleIds.Count;
                registrationCount = _contributions.Registrations.Count(registration => visibleIds.Contains(registration.PluginId));
                pendingApprovals = visibleIds.Count(IsApprovalBlockedLock);
            }
            controlConnected = _connection.Socket?.State == WebSocketState.Open;
        }

        var hostProcessRequired = hostProcess is not null;
        var state = startup switch
        {
            _ when _readiness.Task.IsFaulted => PluginHostState.Failed,
            { IsFaulted: true } => PluginHostState.Failed,
            { IsCanceled: true } => PluginHostState.Canceled,
            _ when shutdown is { IsCompleted: true } => PluginHostState.Stopped,
            _ when shutdown is not null => PluginHostState.Stopping,
            null => PluginHostState.NotStarted,
            _ when !_readiness.Task.IsCompletedSuccessfully => PluginHostState.Starting,
            _ when hostProcess?.Completion.IsCompleted == true => PluginHostState.Exited,
            _ => PluginHostState.Ready
        };
        return new PluginHostStatus(
            state,
            pluginCount,
            registrationCount,
            hostProcessRequired,
            controlConnected,
            pendingApprovals);
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The approval registry is a tiny local read; loading it before discovery keeps
            // every later gate decision off the filesystem.
            _approvals.EnsureApprovalStoreLoaded();

            // Discovery waits on child processes and touches no gated state, so it runs
            // before the lifecycle gate. Holding that gate across it blocked GetStatus for
            // the whole scan (the gate is also what serializes startup against dispose).
            var plan = await _discovery.DiscoverPluginsAsync(_watcher, cancellationToken).ConfigureAwait(false);

            // The host generation's live-child slot (the test process gate): acquired
            // asynchronously out here — never inside the lifecycle lock, which must not
            // be held across an await — so parallel managers cannot oversubscribe a
            // shared runner with process startups. The slot leaves with the spawned
            // child (wired to its completion in DenoRunProcess); the catch below
            // unwinds it when the lifecycle check or the spawn itself fails first.
            var needsHost = plan.Enabled.Any(plugin => plugin.Workers.Count > 0) &&
                (_overlayWorkspaceRoot is null || plan.Enabled.Any(plugin => plugin.Scope == PluginScope.Workspace));
            ChildSlotLease? hostSlot = needsHost
                ? await InternalDenoProcessGate.AcquireAsync(cancellationToken).ConfigureAwait(false)
                : null;

            try
            {
                lock (_lifecycleGate)
                {
                    ObjectDisposedException.ThrowIf(_stopping is not null, this);
                    Start(plan, hostSlot);
                    if (_overlayWorkspaceRoot is not null)
                        _readiness.TrySetResult();
                }

                if (_overlayWorkspaceRoot is not null)
                {
                    if (!HasEnabledWorkspacePlugins)
                        _onWorkspacePluginsEmptied?.Invoke(_overlayWorkspaceRoot, this);
                }
                else
                {
                    RestorePreviouslyActiveOverlays();
                    _readiness.TrySetResult();
                }
            }
            catch
            {
                hostSlot?.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _readiness.TrySetCanceled(cancellationToken);
            _initialRegistryApplied.TrySetResult();
            await CleanupFailedStartupAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            _readiness.TrySetException(exception);
            _initialRegistryApplied.TrySetResult();
            await CleanupFailedStartupAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task CleanupFailedStartupAsync()
    {
        try
        {
            await EnsureStoppedAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Plugin host cleanup failed after startup did not complete.");
        }
    }

    /// <summary>
    ///     Caches the effective REPL policy the kernel computed for a session, keyed by session
    ///     id. A host-derived REPL report (<c>host.repl.spawned</c>) then registers this policy
    ///     with the permission broker for the REPL's pid, preserving the kernel as the permission
    ///     authority (ADR 0020 decision 1). The kernel pre-caches the policy at session start via
    ///     <see cref="DenoReplPolicyCache"/>, which calls this method through
    ///     <see cref="IReplPolicyRegistrar"/>.
    /// </summary>
    internal void RegisterReplPolicy(string sessionId, EffectivePolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(policy);
        _replPolicies[sessionId] = policy;
        _logger.LogDebug("Cached the effective REPL policy for session '{SessionId}'.", sessionId);
    }

    /// <summary>Removes a session's cached REPL policy, so a closed or restarted session's old
    /// policy cannot leak into the next generation (the next session start re-caches).</summary>
    internal void UnregisterReplPolicy(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (_replPolicies.TryRemove(sessionId, out _))
            _logger.LogDebug("Removed the cached REPL policy for session '{SessionId}'.", sessionId);
    }

    public IReadOnlyList<PluginRegistration> GetRegistrations(string extensionPoint)
    {
        lock (_gate)
        {
            return _contributions.Registrations
                .Where(registration => registration.ExtensionPoint == extensionPoint &&
                                       IsPluginActiveLock(registration.PluginId))
                .ToArray();
        }
    }

    /// <summary>Raised after a registry frame published a plugin set, so the configuration
    /// snapshot can pick up changed declarative model providers. Never raised under the gate.</summary>
    internal event Action? ModelProvidersChanged;

    internal static string FormatSessionId(string value) =>
        Guid.TryParse(value, out var parsed) ? parsed.ToString("D") : value;

    private long _generationEpoch;
    private long _pluginLifecycleCounter;
    private readonly Dictionary<string, long> _pluginLifecycleVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lastPluginReloadEpochs = new(StringComparer.Ordinal);

    internal long GenerationEpoch => Interlocked.Read(ref _generationEpoch);

    private void BumpGenerationEpoch()
    {
        Interlocked.Increment(ref _generationEpoch);
        _parentEpochChanged?.Invoke();
    }

    private long PluginLifecycleLock(string pluginId) =>
        _pluginLifecycleVersions.TryGetValue(pluginId, out var version) ? version : 0;

    private void BumpPluginLifecycleLock(string pluginId)
    {
        _publishedPermissions.Remove(pluginId);
        _pluginLifecycleVersions[pluginId] = Interlocked.Increment(ref _pluginLifecycleCounter);
        foreach (var key in _presenterDiagnosticsWarned.Keys)
            if (key.Plugin == pluginId) _presenterDiagnosticsWarned.TryRemove(key, out _);
        InvalidateRelaysForPlugin(pluginId, "plugin_lifecycle_changed");
    }

    private void BumpAllPluginLifecyclesLock()
    {
        foreach (var descriptor in _descriptors)
            BumpPluginLifecycleLock(descriptor.Id);
    }

    private bool LifecycleStillCurrentLock(IReadOnlyDictionary<string, long> lifecycles)
    {
        foreach (var (pluginId, version) in lifecycles)
        {
            if (PluginLifecycleLock(pluginId) != version) return false;
        }
        return true;
    }

    private void ObservePluginReloadEpochsLock(IReadOnlyDictionary<string, int>? reloadEpochs)
    {
        if (reloadEpochs is null) return;
        foreach (var known in _lastPluginReloadEpochs.Keys.ToArray())
        {
            if (reloadEpochs.ContainsKey(known)) continue;
            if (_lastPluginReloadEpochs[known] != 0) BumpPluginLifecycleLock(known);
            _lastPluginReloadEpochs.Remove(known);
        }
        foreach (var (pluginId, epoch) in reloadEpochs)
        {
            var previous = _lastPluginReloadEpochs.TryGetValue(pluginId, out var observed)
                ? observed
                : 0;
            if (previous != epoch)
                BumpPluginLifecycleLock(pluginId);
            _lastPluginReloadEpochs[pluginId] = epoch;
        }
    }

    internal PluginDescriptor? FindActiveDescriptor(string pluginId)
    {
        lock (_gate)
        {
            return _contributions.ActiveDescriptors
                .FirstOrDefault(descriptor => string.Equals(descriptor.Id, pluginId, StringComparison.Ordinal));
        }
    }

    private JsonElement? ResolvePluginSettingsCore(string pluginId, PluginSettingsSchema? schema)
    {
        if (_settingsResolver is not null) return _settingsResolver(pluginId);
        return _runtimeConfiguration?.ResolvePluginSettings(pluginId, schema);
    }

    internal JsonElement ResolveOptions(string pluginId, Func<string, JsonElement?>? fallback = null)
    {
        var schema = FindActiveDescriptor(pluginId)?.SettingsSchema;
        JsonElement? settings = null;
        try
        {
            settings = ResolvePluginSettingsCore(pluginId, schema);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception, "Resolving settings for plugin '{PluginId}' failed; using legacy options.", pluginId);
        }

        var legacy = fallback?.Invoke(pluginId);
        if (settings is not { } resolved) return legacy ?? EmptyOptions;
        if (legacy is not { ValueKind: JsonValueKind.Object } legacyObject) return resolved;
        if (schema is not null) return resolved;
        if (resolved.ValueKind != JsonValueKind.Object) return legacyObject;

        var merged = System.Text.Json.Nodes.JsonNode.Parse(resolved.GetRawText()) as System.Text.Json.Nodes.JsonObject ??
                     new System.Text.Json.Nodes.JsonObject();
        foreach (var property in legacyObject.EnumerateObject())
            merged[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
        return PluginSettingsSchema.ToElement(merged);
    }

    private (JsonElement? Schema, JsonElement? Settings) DescribeOwnPluginSettings(
        string pluginId,
        string? workspaceRoot)
    {
        if (!IsPluginVisibleToWorkspace(pluginId, workspaceRoot)) return (null, null);
        var descriptor = FindActiveDescriptor(pluginId);
        var schema = descriptor?.SettingsSchema;
        JsonElement? settings;
        try
        {
            settings = ResolvePluginSettingsCore(pluginId, schema);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception, "Resolving settings for plugin '{PluginId}' failed.", pluginId);
            settings = null;
        }

        return schema is null
            ? (null, null)
            : (schema.Source.Clone(), settings is { } value ? schema.Mask(value) : null);
    }

    /// <summary>Whether the plugin declared any network grant. Tier 2 scriptable providers
    /// require it: the worker performs the HTTP calls the kernel would otherwise own.</summary>
    internal bool PluginHasNetworkAccess(string pluginId)
    {
        lock (_gate)
        {
            var descriptor = TryGetDescriptorLock(pluginId);
            return descriptor is not null &&
                   IsPluginActiveLock(pluginId) &&
                   (descriptor.Permissions.Net.AllowAll || descriptor.Permissions.Net.Values.Count > 0);
        }
    }

    /// <summary>The model providers declared by currently approved plugins. Parsed from the
    /// kernel-held manifest snapshot, never from a host frame.</summary>
    internal PluginModelProviderCatalogResult SnapshotModelProviders()
    {
        lock (_gate)
        {
            return PluginModelProviderDeclaration.Read(IsContributionsEnabledLock(_overlayWorkspaceRoot)
                ? _contributions.ActiveDescriptors : []);
        }
    }

    private void Start(PluginDiscovery.PluginStartupPlan plan, ChildSlotLease? hostSlot)
    {
        // The contribution engine exists before any generation state is published, so
        // the generation reset and the start seed below both reach it.
        EnsureContributionEngine();
        EnsureToolCoordinator();

        // Publication stays under one lock: a concurrent GetStatus/_connection.PushAsync reader must
        // never observe a half-replaced registry.
        lock (_gate)
        {
            _pluginOrder = plan.Enabled.Select(static plugin => plugin.Id).ToArray();
            _publishedPermissions.Clear();
            _watcher.SetSnapshotLock(plan.LocalRoots, plan.LocalProcessIsolatedRoots, plan.LocalWorkers);
            _descriptors.Clear();
            _descriptors.AddRange(plan.Enabled);
            _descriptorsById.Clear();
            foreach (var item in _descriptors)
                _descriptorsById[item.Id] = item;
            _overlaidUserRoots.Clear();
            foreach (var (pluginId, userRoot) in plan.OverlaidUserRoots)
                _overlaidUserRoots[pluginId] = userRoot;
            _approvals.RecomputeApprovalStatesLock();
            BumpAllPluginLifecyclesLock();
            _lastPluginReloadEpochs.Clear();
            _capabilityGrants.Clear();
            foreach (var descriptor in _descriptors)
            {
                // Approval gate (ADR 0037): an unapproved plugin stays discovered but
                // completely inert — no declarations recorded, no grants, no workers.
                if (IsApprovalBlockedLock(descriptor.Id))
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' declarations are not approved; its workers, MCP servers, triggers, and capabilities stay inactive until approved (%plugin approve {CommandTarget}).",
                        descriptor.Id,
                        descriptor.Id);
                    continue;
                }

                _capabilityGrants[descriptor.Id] = descriptor.Capabilities;
            }

            _contributions.Reset();
            ReconcileDescriptorsLock();
            if (_overlayWorkspaceRoot is null)
                Interlocked.Increment(ref _globalPluginSetGeneration);
        }

        // Outside the gate: Reset cancels any describe pass still awaiting the previous
        // host, and cancellation callbacks must not run while the manager gate is held.
        // Tool descriptors come from the workers this generation spawns, so a previous
        // generation's declarations cannot be served to a run.
        _toolCoordinator?.Reset();

        if (hostSlot is { } lease)
        {
            // The root deno.json must exist before the host process starts: it carries the
            // process import map (host machinery plus the merged plugin entries) that the
            // host and every plugin worker resolve against.
            var rootConfigFile = _modules.WriteRootConfig(plan.ImportMerge.Imports);
            _configPath = WriteConfigFile(_descriptors);
            _process = PluginHostProcess.Start(
                new PluginHostProcessOptions(
                    _denoOptions.Executable,
                    _modules.HostUrl,
                    _socketPath,
                    _configPath,
                    HostId,
                    _modules.SdkUrl,
                    _modules.WorkerEntryUrl,
                    rootConfigFile,
                    _broker,
                    _windowsPipeName),
                _logger,
                lease);
            _sessionRegistry.RegisterPluginHost(_process.ProcessId, HostId);
            _processExitObservation = ObserveExitAsync(_process, _configPath);
        }
        else
        {
            _initialRegistryApplied.TrySetResult();
        }
        StartDynamicMcpCoordinator();
        _watcher.Start(_lifetime.Token);
        // The MCP coordinator missed Start()'s seed (it starts later), so publish the
        // initial declarative snapshot now; the host's own registry payload will
        // union with it when it arrives. Progressive per-plugin seeding rides the same
        // frame: each plugin's declared roots reconcile and commit independently, so
        // one slow pass no longer delays every other plugin's contribution. The MCP
        // delivery filters its McpDiscover subset from the same snapshot; approval-
        // blocked plugins seed nothing.
        PluginRegistration[] initialSnapshot;
        string[] seedPlugins;
        lock (_gate)
        {
            initialSnapshot = _contributions.Registrations.ToArray();
            seedPlugins = _descriptors
                .Where(descriptor => IsPluginActiveLock(descriptor.Id) &&
                                     descriptor.Extensions.Any(static entry => SkillsContributionKind.Instance.OwnsExtensionKind(entry.Kind)))
                .Select(static descriptor => descriptor.Id)
                .ToArray();
        }

        _contributions.Seed(new ContributionFrameInput(
            initialSnapshot,
            ContributionFrameInput.NoForcedPlugins,
            seedPlugins));
        BumpGenerationEpoch();
    }

    private void StartDynamicMcpCoordinator()
    {
        _adjustmentChain = new McpAdjustmentChain(
            (pluginId, exportName, extensionPoint, request, cancellationToken) =>
                InvokeExtensionPointAsync(
                    pluginId,
                    exportName,
                    extensionPoint,
                    request,
                    cancellationToken),
            _logger);
        UpdateAdjustmentSnapshot();
        var coordinator = new PluginMcpCoordinator(
            DiscoverDynamicMcpAsync,
            CreateDynamicMcpGenerationAsync,
            _logger,
            _adjustmentChain,
            getPluginWorkspaceRoot: GetPluginWorkspaceRoot,
            perWorkspaceRoots: _overlayWorkspaceRoot is null && _workspaceRegistry is not null);
        coordinator.Start();
        lock (_gate) _dynamicMcpCoordinator = coordinator;
    }

    /// <summary>Recomputes the MCP adjustment topology (ADR 0034): dependency-
    /// topological plugin order, per-plugin declared dependencies, and the live
    /// McpAdjust registrations. Called on startup, on every host registry payload,
    /// and after declarative reloads.</summary>
    private void UpdateAdjustmentSnapshot()
    {
        var chain = _adjustmentChain;
        if (chain is null) return;

        McpAdjustmentSnapshot snapshot;
        lock (_gate)
        {
            var dependencies = _descriptors.ToDictionary(
                static descriptor => descriptor.Id,
                static descriptor => descriptor.Dependencies);
            var adjusters = _contributions.Registrations
                .Where(registration => registration.ExtensionPoint == ReplExtensionPointName.McpAdjust)
                .Select(registration => new McpAdjusterRegistration(registration.PluginId, registration.ExportName))
                .Distinct()
                .ToList();
            snapshot = new McpAdjustmentSnapshot(_pluginOrder, dependencies, adjusters);
        }

        chain.UpdateSnapshot(snapshot);
    }

    internal bool LocalPluginSetDiffers() => _watcher.LocalPluginSetDiffers();
    internal void StopPluginWatcher() => _watcher.Stop();
    internal void OnPluginFileChanged(object sender, FileSystemEventArgs args) => _watcher.OnPluginFileChanged(sender, args);
    internal void OnApprovalFileChanged(object sender, FileSystemEventArgs args) => _watcher.OnApprovalFileChanged(sender, args);

    private Task? StartNextGenerationLock()
    {
        if (_externallyStopped) return null;
        _process = null;
        _configPath = null;
        _starting = null;
        _stopping = null;
        _readiness = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _initialRegistryApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _lifetime = new CancellationTokenSource();
        RegistryChanges = Channel.CreateBounded<PluginRegistration[]>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        var startupToken = _lifetime.Token;
        _logger.LogInformation("Starting a fresh plugin host generation with the recomputed plugin set.");
        // Bound the new generation's discovery to its own lifetime: a dispose racing
        // the restart cancels the scan instead of letting it complete against a stopped
        // manager. StartCoreAsync yields immediately, so assigning under the lock is
        // safe and closes the NotStarted observation window.
        _starting = StartCoreAsync(startupToken);
        lock (_gate) _registryChangesReplaced.TrySetResult();
        return _starting;
    }

    /// <summary>Ships the updated plugin config to the host
    /// via <c>plugin.reload</c>, so the host rebuilds that worker (and its dependents) with the
    /// latest permissions. Config/dependency changes re-resolve the descriptor; pure source edits
    /// reload with the same config so new module text is picked up. A re-read whose declaration
    /// fingerprint no longer matches the persisted approval instead stops the plugin's workers
    /// and clears its declarations — the change-revokes rule of ADR 0037.</summary>
    internal static PluginDescriptor? NormalizeReloadedDescriptor(
        PluginDescriptor owner,
        PluginDescriptor reloaded)
    {
        if (!string.Equals(reloaded.Id, owner.Id, StringComparison.Ordinal)) return null;
        return reloaded with
        {
            Scope = owner.Scope,
            WorkspaceRoot = owner.WorkspaceRoot,
            RegistryModuleIdentity = owner.RegistryModuleIdentity
        };
    }

    private async Task ReloadChangedPluginAsync(string changedPath, PluginDescriptor owner, CancellationToken generation)
    {
        _logger.LogDebug(
            "Watched change at '{Path}' reloads plugin '{PluginId}'.",
            changedPath,
            owner.Id);
        if (_overlayWorkspaceRoot is null)
            Interlocked.Increment(ref _globalPluginSetGeneration);
        _approvals.EnsureApprovalStoreLoaded();

        // Re-resolve the descriptor from disk so manifest, permission, and mcp.json
        // changes apply. A failed re-read keeps the previous snapshot active — the same
        // last-known-good rule the kernel applies to its own configuration reloads —
        // and must degrade visibly, not silently.
        PluginHostConfigPlugin? replacement = null;
        var shipOwnerReload = true;
        var effectiveVariables = owner is { Scope: PluginScope.Workspace, WorkspaceRoot: { Length: > 0 } ownerWorkspaceRoot }
            ? _manifestVariables?.WithWorkspace(ownerWorkspaceRoot)
            : _manifestVariables;
        if (CompatibilityPluginAdapters.TryLoad(
                owner.RootDirectory,
                effectiveVariables,
                _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions(),
                allowStandalone: true,
                out _,
                out var rawReloaded,
                out var loadFailure) && rawReloaded is not null)
        {
            if (NormalizeReloadedDescriptor(owner, rawReloaded) is not { } reloaded)
            {
                _watcher.RequestRestart(generation);
                return;
            }

            string? baseUserRoot;
            lock (_gate) _overlaidUserRoots.TryGetValue(reloaded.Id, out baseUserRoot);
            if (baseUserRoot is not null &&
                reloaded.Scope == PluginScope.Workspace &&
                CompatibilityPluginAdapters.TryLoad(
                    baseUserRoot,
                    _manifestVariables,
                    _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions(),
                    allowStandalone: true,
                    out _,
                    out var baseUserDescriptor,
                    out _) && baseUserDescriptor is not null &&
                string.Equals(baseUserDescriptor.Id, reloaded.Id, StringComparison.Ordinal))
            {
                reloaded = reloaded with
                {
                    Imports = PluginDiscovery.MergeOverlayImports(
                        baseUserDescriptor.RootDirectory, baseUserDescriptor.Imports,
                        reloaded.RootDirectory, reloaded.Imports)
                };
            }

            if (!PluginImportMerger.SameMapping(owner.Imports, reloaded.Imports))
            {
                // The process import map is baked into the root deno.json at host
                // start; an in-process worker reload cannot add or change entries.
                _logger.LogWarning(
                    "Plugin '{PluginId}' import map changed; the host process import map is fixed at startup. " +
                    "Restart the host process to apply it — the worker still reloads with the previous map.",
                    owner.Id);
            }
            // Approval gate first (ADR 0037): fingerprint the re-read declarations
            // before anything ships. A mismatch (or first sighting) revokes —
            // stops the workers, clears the declarations — and the plugin returns
            // to pending until re-approved; a revert to the approved shape re-matches
            // the still-stored record and reactivates through the upsert path. The
            // whole pass runs under the reconcile serialization so a concurrent
            // approve/revoke cannot interleave its frames with these.
            await _reconcile.WaitAsync(generation).ConfigureAwait(false);
            _logger.LogDebug(
                "Plugin '{PluginId}' reload holds the reconcile pass; approval blocked: {Blocked}.",
                owner.Id,
                _approvals.IsApprovalBlocked(reloaded.Id));
            try
            {
                HashSet<string> previouslyBlocked;
                lock (_gate)
                {
                    previouslyBlocked = _approvals.BlockedIdsLock();
                    ReplaceDescriptorLock(reloaded);
                    _approvals.RecomputeApprovalStatesLock();
                }

                if (_approvals.IsApprovalBlocked(reloaded.Id))
                {
                    if (!previouslyBlocked.Contains(reloaded.Id))
                        _logger.LogWarning(
                            "Plugin '{PluginId}' declarations changed since approval; its approval is revoked " +
                            "and the plugin stays inactive until re-approved (%plugin approve {CommandTarget}).",
                            reloaded.Id,
                            reloaded.Id);
                    await ApplyApprovalSnapshotAsync(previouslyBlocked, owner).ConfigureAwait(false);
                    shipOwnerReload = false;
                }
                else if (RequiresProcessIsolation(reloaded))
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' requires process isolation and cannot be reloaded in-process.", owner.Id);
                    shipOwnerReload = false;
                }
                else
                {
                    var config = BuildConfig([reloaded]);
                    replacement = config.Plugins.FirstOrDefault();
                    // The re-read worker's module text and declarations can change
                    // what its exports return while its registration records stay
                    // identical, so the reloaded plugin's MCP discovery and skill
                    // generators re-run in the forced form — but only AFTER the
                    // reload completes. The mark defers the force to the registry
                    // frame whose epoch proves the worker was replaced: forcing now
                    // would invoke the outgoing worker, and the unchanged export-set
                    // frame that follows a reload would never re-run it. The mark
                    // precedes the snapshot pass because a blocked→active owner's
                    // upsert reload ships from inside it.
                    lock (_gate)
                    {
                        _contributions.MarkReloadForce(reloaded.Id);
                    }

                    // Declarations and capability grants follow the re-read manifest
                    // (authority stays in the kernel); dependents a re-approval just
                    // unblocked join through the same snapshot pass.
                    await ApplyApprovalSnapshotAsync(previouslyBlocked).ConfigureAwait(false);
                    if (previouslyBlocked.Contains(reloaded.Id))
                    {
                        // The owner just transitioned blocked→active and already
                        // received its upsert from the snapshot pass.
                        shipOwnerReload = false;
                    }
                    else
                    {
                        foreach (var worker in owner.Workers)
                            await SendReloadAsync(owner.Id, worker.ExportName, replacement)
                                .ConfigureAwait(false);
                        shipOwnerReload = false;
                    }
                }
            }
            finally
            {
                _reconcile.Release();
            }
        }

        else
        {
            _logger.LogWarning(
                "Plugin '{PluginId}' could not be re-read after a watched change; its previous declarations remain active ({Failure}).",
                owner.Id,
                loadFailure);
        }

        if (shipOwnerReload)
        {
            // An in-process reload that cannot apply (isolation or import-map change)
            // still restarts the owner with its previous config so new module text is
            // picked up — but never against the approval gate: a concurrent revoke must
            // not let this resurrect old grants.
            if (!_approvals.IsApprovalBlocked(owner.Id))
            {
                // The replacement worker's module text may change what its exports
                // return over unchanged registration records; the mark defers the
                // forced rediscovery to the post-reload frame (its epoch proves the
                // worker was replaced), exactly like the ordinary reload path above.
                lock (_gate)
                {
                    _contributions.MarkReloadForce(owner.Id);
                }

                foreach (var worker in owner.Workers)
                    await SendReloadAsync(owner.Id, worker.ExportName, replacement).ConfigureAwait(false);
            }
        }
    }

    private Task<bool> SendReloadAsync(string pluginId, string exportName, PluginHostConfigPlugin? replacement)
    {
        return SendPluginLifecycleAsync(new PluginReloadPayload(pluginId, exportName, replacement), "reload");
    }

    /// <summary>Stops one worker and its transitive dependents without restarting them —
    /// the revocation form of <c>plugin.reload</c> (ADR 0037): the workers leave the host
    /// set entirely instead of rebooting with stale grants.</summary>
    private Task<bool> SendStopAsync(string pluginId, string exportName)
    {
        return SendPluginLifecycleAsync(
            new PluginReloadPayload(pluginId, exportName, null, Stop: true),
            "stop");
    }

    /// <summary>Sends one lifecycle frame; the result is whether it was delivered, so the
    /// reconcile pass can fall back to a generation restart when a frame is lost.</summary>
    private async Task<bool> SendPluginLifecycleAsync(PluginReloadPayload payload, string action)
    {
        WebSocket? socket;
        CancellationToken lifetimeToken;
        lock (_gate)
        {
            socket = _connection.Socket;
            lifetimeToken = _lifetime.Token;
        }

        if (socket is not { State: WebSocketState.Open })
        {
            _logger.LogWarning(
                "Plugin {Action} for '{PluginId}/{ExportName}' skipped: host not connected.",
                action,
                payload.PluginId,
                payload.ExportName);
            return false;
        }

        try
        {
            var delivered = await _connection.PushAsync(
                socket,
                new ReplEnvelope(
                    EnvelopeVersion,
                    ReplMessageType.PluginReload,
                    Guid.NewGuid().ToString("N"),
                    JsonSerializer.SerializeToElement(payload, PluginHostJsonContext.Default.PluginReloadPayload)),
                lifetimeToken).ConfigureAwait(false);
            if (!delivered)
            {
                _logger.LogWarning(
                    "Plugin {Action} request for '{PluginId}/{ExportName}' could not be delivered (the host connection is detached).",
                    action,
                    payload.PluginId,
                    payload.ExportName);
                return false;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // A lifecycle frame racing the generation's shutdown dies with it; treat it
            // as undelivered rather than surfacing a raw cancellation out of the command.
            _logger.LogDebug(
                exception,
                "Plugin {Action} for '{PluginId}/{ExportName}' was cut off by shutdown.",
                action,
                payload.PluginId,
                payload.ExportName);
            return false;
        }

        _logger.LogInformation(
            "Plugin {Action} requested for '{PluginId}/{ExportName}'.",
            action,
            payload.PluginId,
            payload.ExportName);
        return true;
    }

    /// <summary>
    ///     Requests one extension point call on one plugin worker through the host connection and
    ///     waits for the outcome. The request rides the general <c>host.invoke</c> request-response
    ///     message family: the kernel sends the instruction with a correlation id, the host invokes
    ///     the plugin worker's <c>Remote&lt;T&gt;</c> surface directly in-process (ADR 0020 §7.2,
    ///     replacing the retired <c>extension.invoke</c> protocol), and answers
    ///     <c>host.invokeResult</c> / <c>host.invokeError</c> echoing that id. Failure semantics are
    ///     unchanged: an error response becomes <see cref="ExtensionCallOutcome.Error"/> and the call
    ///     cancels after <paramref name="timeout"/> (default <see cref="InvokeTimeout"/>) or when the
    ///     host disconnects.
    /// </summary>
    /// <param name="cancellableCallId">When set, cooperative cancellation is propagated to the
    /// worker: a timeout, a caller cancellation, or host shutdown posts a
    /// <c>host.invokeCancel</c> frame so the worker aborts the handler's signal instead of
    /// leaving it running unobserved. A worker that ignores the abort keeps running — the
    /// host has no per-call termination (killing it would discard the plugin's other state),
    /// so the signal is the whole mechanism.</param>
    /// <param name="pluginId">The plugin whose worker serves the extension point.</param>
    /// <param name="exportName">The worker export that carries the extension point.</param>
    /// <param name="extensionPoint">The extension point name to invoke.</param>
    /// <param name="request">The JSON payload delivered to the handler; null when the
    /// extension point takes no arguments.</param>
    /// <param name="cancellationToken">Cancels the caller's wait for the outcome.</param>
    /// <param name="timeout">Bounds the handler's run; null uses <see cref="InvokeTimeout"/>.</param>
    public async Task<ExtensionCallOutcome> InvokeExtensionPointAsync(
        string pluginId,
        string exportName,
        string extensionPoint,
        JsonElement? request,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        string? cancellableCallId = null)
    {
        // Approval gate (ADR 0037): a stopped-but-registered worker would otherwise be
        // woken on demand (ADR 0035), so refusal happens here — the kernel authority —
        // before any frame reaches the host.
        if (_approvals.IsApprovalBlocked(pluginId))
            return ExtensionCallOutcome.Error(
                "plugin_pending_approval",
                $"Plugin '{pluginId}' declarations are not approved ({extensionPoint}).");
        if (IsPluginDisabled(pluginId))
            return ExtensionCallOutcome.Error(
                "plugin_disabled",
                $"Plugin '{pluginId}' is disabled ({extensionPoint}).");

        return await _connection.InvokeExtensionPointAsync(pluginId, exportName, extensionPoint,
            request, cancellationToken, _lifetime, timeout, cancellableCallId).ConfigureAwait(false);
    }

    /// <summary>The current host-wide plugin tool declarations as provider-visible functions.</summary>
    public IReadOnlyList<AIFunction> SnapshotPluginTools() =>
        ForWorkspace(null).SnapshotPluginTools();

    private IReadOnlyList<AIFunction> SnapshotPluginToolsCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        var tools = _toolCoordinator?.SnapshotTools() ?? [];
        return
        [
            .. tools.Where(tool =>
                !tool.AdditionalProperties.TryGetValue("pluginId", out var pluginId) ||
                pluginId is not string id || IsPluginVisibleToWorkspace(id, workspaceRoot))
        ];
    }

    /// <summary>Whether plugin contributions reach Agent turns process-wide.</summary>
    internal bool ContributionsEnabled => _contributionsEnabled;

    private bool IsContributionsEnabledCore(string? workspaceRoot)
    {
        if (_parentEnablementCheck is not null)
            return _parentEnablementCheck(workspaceRoot ?? _overlayWorkspaceRoot);
        if (!_contributionsEnabled) return false;
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return true;
        var normalized = WorkspacePaths.Normalize(workspaceRoot);
        return !_workspaceContributionsEnabled.TryGetValue(normalized, out var enabled) || enabled;
    }

    private bool IsContributionsEnabledLock(string? workspaceRoot) =>
        IsContributionsEnabledCore(workspaceRoot);

    internal string? GetPluginWorkspaceRootLock(string pluginId) =>
        TryGetDescriptorLock(pluginId)?.WorkspaceRoot;

    private static bool IsDescriptorScopedToWorkspace(PluginDescriptor descriptor, string? workspaceRoot) =>
        descriptor.Scope.IsVisibleToWorkspace(descriptor.WorkspaceRoot, workspaceRoot);

    private bool IsPluginVisibleToWorkspaceLock(string pluginId, string? workspaceRoot)
    {
        if (!IsContributionsEnabledLock(workspaceRoot) || !IsPluginActiveLock(pluginId)) return false;
        return TryGetDescriptorLock(pluginId) is not { } descriptor ||
               IsDescriptorScopedToWorkspace(descriptor, workspaceRoot);
    }

    private bool IsPluginVisibleToWorkspace(string pluginId, string? workspaceRoot)
    {
        lock (_gate) return IsPluginVisibleToWorkspaceLock(pluginId, workspaceRoot);
    }

    // Calls dispatch concurrently. Keep the receipt order even for withdrawals so
    // an older in-flight publish cannot restore a set after its replacement.
    private sealed record PermissionPublication(long Order, HashSet<string> Names);

    private readonly Dictionary<string, Dictionary<string, PermissionPublication>> _publishedPermissions =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _permissionResets = new(WorkspacePaths.PathComparer);

    internal bool TryPublishPermissionProfiles(WebSocket socket, string pluginId, JsonElement payload, long receiptOrder)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("names", out var values) || values.ValueKind != JsonValueKind.Array ||
            values.GetArrayLength() > 16) return false;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
            if (property.Name is not ("names" or "sessionId" or "workspaceRoot") || !fields.Add(property.Name))
                return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values.EnumerateArray())
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 64 } name ||
                !names.Add(name)) return false;

        var root = _overlayWorkspaceRoot;
        if (payload.TryGetProperty("sessionId", out var session))
        {
            if (session.ValueKind != JsonValueKind.String || !AgentSessionId.TryParse(session.GetString(), out var id))
                return false;
            if (ResolveSessionWorkspaceRoot(id) is not { Length: > 0 } resolved ||
                !TryNormalizeWorkspaceRoot(resolved, out root)) return false;
        }
        if (payload.TryGetProperty("workspaceRoot", out var requested))
        {
            if (requested.ValueKind != JsonValueKind.String || requested.GetString() is not { Length: > 0 and <= 4096 } path ||
                !Path.IsPathFullyQualified(path) || !TryNormalizeWorkspaceRoot(path, out var normalized))
                return false;
            root ??= _workspaceRegistry?.ListKnownRoots().FirstOrDefault(item => WorkspacePaths.PathComparer.Equals(item, normalized));
            if (!WorkspacePaths.PathComparer.Equals(root, normalized)) return false;
        }
        if (string.IsNullOrWhiteSpace(root) ||
            (_overlayWorkspaceRoot is not null && !WorkspacePaths.PathComparer.Equals(root, _overlayWorkspaceRoot)))
            return false;
        lock (_gate)
        {
            if (_connection.Socket != socket || TrySnapshotAuthorizedPluginLock(pluginId, root) is not { } active ||
                active.LifecycleVersion > receiptOrder || _permissionResets.GetValueOrDefault(root) > receiptOrder ||
                !active.Descriptor.Capabilities.Contains(ReplCapabilityName.PermissionsPublish)) return false;
            if (names.Any(name => !active.Descriptor.Extensions.Any(entry =>
                    entry.PermissionProfile is { Dynamic: true } profile && profile.Name == name))) return false;
            if (!_publishedPermissions.TryGetValue(pluginId, out var workspaces))
                _publishedPermissions[pluginId] = workspaces = new(WorkspacePaths.PathComparer);
            if (workspaces.TryGetValue(root, out var current) && current.Order >= receiptOrder) return false;
            workspaces[root] = new PermissionPublication(receiptOrder, names);
            return true;
        }
    }

    private PermissionLayer[] SnapshotPermissionProfilesCore(string? workspaceRoot)
    {
        if (workspaceRoot is { Length: > 0 }) workspaceRoot = WorkspacePaths.Normalize(workspaceRoot);
        (string PluginId, PluginSettingsSchema? Schema, PermissionProfileLoader.Entry[] Profiles)[] candidates;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot) || _lifetime.IsCancellationRequested) return [];
            candidates = PublishedDescriptorsLock()
                .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot))
                .OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal)
                .Select(descriptor => (
                    descriptor.Id,
                    descriptor.SettingsSchema,
                    descriptor.Extensions
                        .Select(static item => item.PermissionProfile)
                        .OfType<PermissionProfileLoader.Entry>()
                        .Where(entry => !entry.Dynamic || workspaceRoot is not null &&
                            _publishedPermissions.GetValueOrDefault(descriptor.Id)?.GetValueOrDefault(workspaceRoot)
                                ?.Names.Contains(entry.Name) == true)
                        .ToArray()))
                .Where(static pair => pair.Item3.Length > 0)
                .ToArray();
        }

        var resolved = new List<PermissionLayer>();
        foreach (var (pluginId, schema, profiles) in candidates)
        {
            var options = ResolveOptions(pluginId);
            foreach (var declaration in profiles)
            {
                var setting = schema?.Root.Properties?.GetValueOrDefault(declaration.Name);
                if (setting is { Type: "boolean" })
                {
                    var enabled = options.ValueKind == JsonValueKind.Object &&
                                  options.TryGetProperty(declaration.Name, out var value)
                        ? value.ValueKind : setting.Default?.ValueKind;
                    if (enabled != JsonValueKind.True) continue;
                }
                resolved.Add(declaration.Layer with
                {
                    PluginProfile = declaration.Name,
                    Source = $"plugin:{pluginId}/{declaration.Name}"
                });
            }
        }

        return resolved.ToArray();
    }

    /// <summary>Enables or disables plugin contributions host-wide or for one workspace. The
    /// plugin host keeps running while all Agent-facing snapshots and hooks are gated consistently.</summary>
    internal void SetContributionsEnabled(bool enabled, string? workspaceRoot = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalized = WorkspacePaths.Normalize(workspaceRoot);
                if (_workspaceContributionsEnabled.TryGetValue(normalized, out var current) && current == enabled)
                    return;
                _workspaceContributionsEnabled[normalized] = enabled;
                if (!enabled)
                {
                    _permissionResets[normalized] = Interlocked.Increment(ref _pluginLifecycleCounter);
                    foreach (var workspaces in _publishedPermissions.Values) workspaces.Remove(normalized);
                    InvalidateRelaysForWorkspace(normalized, "plugins_disabled");
                }
            }
            else
            {
                if (_contributionsEnabled == enabled) return;
                _contributionsEnabled = enabled;
                _contributions.RefreshEnablementLock(DescriptorsForPublicationLock());
                BumpAllPluginLifecyclesLock();
            }
        }
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var overlay = TryGetActiveOverlay(workspaceRoot);
            if (!ReferenceEquals(overlay, this))
                overlay.RefreshEnablementGate();
            else
                BumpGenerationEpoch();
        }
        else
        {
            BumpGenerationEpoch();
            foreach (var overlay in SnapshotOverlayHosts())
            {
                if (overlay.IsReady)
                    overlay.RefreshEnablementGate();
            }
        }
        _skillCatalog?.RefreshPluginEnablement(workspaceRoot);
        _logger.LogInformation(
            "Plugin contributions{Scope} are {State}.",
            string.IsNullOrWhiteSpace(workspaceRoot) ? string.Empty : $" for '{workspaceRoot}'",
            enabled ? "enabled" : "disabled");
    }

    private void RefreshEnablementGate()
    {
        lock (_gate)
        {
            _contributions.RefreshEnablementLock(DescriptorsForPublicationLock());
            BumpAllPluginLifecyclesLock();
        }
        BumpGenerationEpoch();
    }

    /// <summary>Republishes the active contribution set after a live configuration
    /// change toggled per-plugin enablement. Re-enabled plugins rejoin the active descriptors
    /// and their tool exports are forced through a describe pass.</summary>
    internal void RefreshPluginEnablement()
    {
        ContributionFrameInput? frame;
        lock (_gate)
        {
            frame = _contributions.RefreshEnablementLock(DescriptorsForPublicationLock());
            if (frame is not null)
            {
                foreach (var pluginId in frame.PerPluginTargets)
                    BumpPluginLifecycleLock(pluginId);
            }
        }
        if (frame is not null)
            _contributions.OnRegistryFrame(frame);
        BumpGenerationEpoch();
        foreach (var overlay in SnapshotOverlayHosts())
            overlay.RefreshPluginEnablement();
    }

    internal void NotifyConfigurationChanged() => RefreshPluginEnablement();

    private bool IsBuiltInPluginEnabled(string pluginId)
    {
        if (_pluginEnabledResolver is not null) return _pluginEnabledResolver(pluginId);
        return _runtimeConfiguration?.IsPluginEnabled(pluginId) ?? true;
    }

    private bool IsPluginDisabledLock(string pluginId)
    {
        if (TryGetDescriptorLock(pluginId) is not { IsBuiltIn: true })
            return false;
        return !IsBuiltInPluginEnabled(pluginId);
    }

    private bool IsPluginDisabled(string pluginId)
    {
        lock (_gate) return IsPluginDisabledLock(pluginId);
    }

    private bool IsPluginActiveLock(PluginDescriptor descriptor) =>
        !IsApprovalBlockedLock(descriptor.Id) &&
        (!descriptor.IsBuiltIn || IsBuiltInPluginEnabled(descriptor.Id));

    private bool IsPluginActiveLock(string pluginId) =>
        !IsApprovalBlockedLock(pluginId) && !IsPluginDisabledLock(pluginId);

    /// <summary>Completes when no plugin tool describe pass is running or queued. Internal
    /// test observability: a registry frame's reconciliation is observable deterministically
    /// instead of by polling the tool list.</summary>
    internal Task PluginToolsIdle => _toolCoordinator?.FlightIdle ?? Task.CompletedTask;

    /// <summary>Completes after registry-triggered contribution passes have drained.</summary>
    internal Task ContributionsIdle => _contributions.FlightIdle;

    private async Task EnsureDynamicMcpWorkspaceCoreAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        if (!IsContributionsEnabledCore(workspaceRoot) || string.IsNullOrWhiteSpace(workspaceRoot)) return;
        await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        var coordinator = Volatile.Read(ref _dynamicMcpCoordinator);
        if (coordinator is null) return;
        await coordinator.EnsureWorkspaceGenerationsAsync(
                workspaceRoot,
                pluginId => IsPluginVisibleToWorkspace(pluginId, workspaceRoot),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<McpServerGeneration.McpServerLease>> AcquireDynamicMcpLeasesCoreAsync(
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        var coordinator = Volatile.Read(ref _dynamicMcpCoordinator);
        if (coordinator is null) return [];
        return await coordinator.AcquireLeasesAsync(
                workspaceRoot,
                pluginId => IsPluginVisibleToWorkspace(pluginId, workspaceRoot),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public IReadOnlyList<MaieuticsMcpServerInfo> GetDynamicMcpServerInfos() =>
        ForWorkspace(null).GetDynamicMcpServerInfos();

    private IReadOnlyList<MaieuticsMcpServerInfo> GetDynamicMcpServerInfosCore(string? workspaceRoot)
    {
        return IsContributionsEnabledCore(workspaceRoot)
            ? Volatile.Read(ref _dynamicMcpCoordinator)?
                .GetServerInfos(pluginId => IsPluginVisibleToWorkspace(pluginId, workspaceRoot), workspaceRoot) ?? []
            : [];
    }

    /// <summary>Re-runs MCP discovery for every plugin and reconnects every published MCP
    /// server. Used by the frontend management surface; a host without a started coordinator
    /// answers false instead of throwing.</summary>
    internal async Task<bool> RefreshDynamicMcpAsync(CancellationToken cancellationToken)
    {
        var refreshed = false;
        if (Volatile.Read(ref _dynamicMcpCoordinator) is not null)
        {
            await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _dynamicMcpCoordinator) is { } coordinator)
            {
                PluginRegistration[] registrations;
                lock (_gate) registrations = _contributions.Registrations.ToArray();
                refreshed |= await coordinator.RefreshAsync(registrations).WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        foreach (var overlay in SnapshotOverlayHosts())
            refreshed |= await overlay.RefreshDynamicMcpAsync(cancellationToken).ConfigureAwait(false);

        return refreshed;
    }

    public IReadOnlyList<McpServerGeneration> SnapshotDynamicMcpGenerations() =>
        ForWorkspace(null).SnapshotDynamicMcpGenerations();

    private IReadOnlyList<McpServerGeneration> SnapshotDynamicMcpGenerationsCore(string? workspaceRoot)
    {
        return IsContributionsEnabledCore(workspaceRoot)
            ? Volatile.Read(ref _dynamicMcpCoordinator)?
                .SnapshotGenerations(pluginId => IsPluginVisibleToWorkspace(pluginId, workspaceRoot), workspaceRoot) ?? []
            : [];
    }

    /// <summary>
    ///     Instructs the plugin host to derive a Deno REPL process (ADR 0020, B5b) and waits for
    ///     the outcome. The kernel decides the entry module, the complete child environment, and the
    ///     static permission shell; the host executes the derive and reports <c>host.repl.spawned</c>
    ///     / <c>host.repl.deriveFailed</c>. This method completes when the spawned report has been
    ///     processed (the pid is registered with the session registry and the permission broker by
    ///     <see cref="RegisterHostRepl"/>), or when the host reports a pre-pid failure. The host may
    ///     have emitted <c>host.repl.exited</c> already (an init-stage crash balances the spawn);
    ///     the caller observes the REPL's eval connection or its own completion instead.
    ///     <para>Correlation: the host does not echo the instruction's correlation id on its reports
    ///     (B5a), so the completion is matched by session id and generation — a report for a
    ///     session/generation this kernel did not ask it to derive is ignored here (it still
    ///     registers the pid through the spawned path). A host that derives concurrently for the
    ///     same session would be ambiguous; the session factory serializes one derive per session.</para>
    /// </summary>
    public Task<ReplDeriveOutcome> RequestReplDeriveAsync(
        HostReplDerivePayload derive,
        CancellationToken cancellationToken) =>
        _connection.RequestReplDeriveAsync(derive, _lifetime, cancellationToken);

    /// <summary>Runs the receiving loop for a plugin host WebSocket attached by the control host.
    /// One host connection is live at a time: a second attach while one is live is refused with a
    /// policy-violation close (mirroring how the REPL session hosts reject a second attach) so it
    /// can never overwrite the live socket, outbound queue, or writer.</summary>
    public async Task AttachHostAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        CancellationToken generation;
        lock (_lifecycleGate)
        {
            generation = _stopping is null ? _lifetime.Token : new CancellationToken(canceled: true);
        }
        var process = Volatile.Read(ref _process);
        await _connection.AttachAsync(socket, cancellationToken, generation,
            () => ReferenceEquals(Volatile.Read(ref _process), process),
            bytes => _connection.HandleMessage(bytes, DispatchHostMessage), ReleaseHostReplRegistrations, HandleHostBinaryMessage).ConfigureAwait(false);
    }

    private Task EnsureStoppedAsync()
    {
        lock (_lifecycleGate)
        {
            return _stopping ??= StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        await Task.Yield();
        using var shutdownBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30), _timeProvider);
        _readiness.TrySetCanceled();
        CompleteInitialRegistryApplied();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        InvalidateAllRelays("host_stopping");
        _connection.FailPending("The plugin host is stopping.");
        await _watcher.StopAsync(shutdownBudget.Token).ConfigureAwait(false);
        await StopAllOverlayHostsAsync(shutdownBudget.Token, permanent: _externallyStopped).ConfigureAwait(false);
        if (_externallyStopped && _overlayWorkspaceRoot is null)
            _capabilityQueue.Writer.TryComplete();

        PluginMcpCoordinator? coordinator;
        PluginToolCoordinator? tools;
        lock (_gate)
        {
            coordinator = _dynamicMcpCoordinator;
            _dynamicMcpCoordinator = null;
            tools = _toolCoordinator;
            _toolCoordinator = null;
        }

        if (coordinator is not null) await coordinator.DisposeAsync().ConfigureAwait(false);
        if (tools is not null) await tools.DisposeAsync().ConfigureAwait(false);
        ClearSkillContributions();
        RegistryChanges.Writer.TryComplete();
        if (_process is not null)
        {
            await _process.StopAsync().ConfigureAwait(false);
            await _processExitObservation.ConfigureAwait(false);
        }
        else if (_configPath is not null)
            try
            {
                File.Delete(_configPath);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup must not mask shutdown.
            }

        // The successor cannot attach while the old receiver still owns its slot.
        await _connection.WaitForDetachAsync(shutdownBudget.Token).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    /// <summary>Joins startup and restart from the external stop caller. Both may
    /// await teardown themselves, so joining either in StopCoreAsync would deadlock.</summary>
    private async Task ObserveInFlightRestartAsync(Task? inFlightRestart, Task? inFlightStartup)
    {
        if (inFlightRestart is null && inFlightStartup is null) return;

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            if (inFlightRestart is not null)
                await inFlightRestart.WaitAsync(budget.Token).ConfigureAwait(false);
            if (inFlightStartup is not null)
                await inFlightStartup.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The restart handles its own failures, and a joined startup already reported
            // its outcome through readiness; observing them here must not surface their
            // cancellation or fault as the stop's own failure.
            _logger.LogWarning(
                exception,
                "The plugin host restart or startup was still unwinding when the host stopped.");
        }
    }

    private async Task ObserveExitAsync(PluginHostProcess pluginProcess, string path)
    {
        try
        {
            await pluginProcess.Completion.ConfigureAwait(false);
            _logger.LogWarning(
                "Plugin host exited with code {ExitCode} (pid {ProcessId}).",
                pluginProcess.ExitCode ?? -1,
                pluginProcess.ProcessId);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Plugin host exit observation failed for pid {ProcessId}.",
                pluginProcess.ProcessId);
        }
        finally
        {
            CompleteInitialRegistryApplied();
            _sessionRegistry.UnregisterPluginHost(pluginProcess.ProcessId);
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    internal static bool RequiresProcessIsolation(PluginDescriptor descriptor)
    {
        return string.Equals(descriptor.Isolation, "process", StringComparison.OrdinalIgnoreCase) ||
               descriptor.Permissions.Run.AllowAll || descriptor.Permissions.Run.Values.Count > 0 ||
               descriptor.Permissions.Ffi.AllowAll || descriptor.Permissions.Ffi.Values.Count > 0;
    }

    internal bool IsApprovalBlockedLock(string pluginId) => _approvals.IsApprovalBlockedLock(pluginId);

    /// <summary>The manager's state gate, shared with the contribution adapters of this
    /// assembly: they take the same lock the contribution dictionaries took before the
    /// framework extraction. Never held across an await.</summary>
    internal Lock Gate => _gate;

    /// <summary>Captures one skills reconcile pass's host-state input under
    /// <see cref="_gate" /> — the pass's only gate section before its awaits: the
    /// generation token, the descriptor (collapsed to null when the plugin is gone or
    /// approval-blocked), its declared Skills entries, its live Skills exports, and its
    /// held-slot state.</summary>
    internal SkillPassInput CaptureSkillPassInputLock(
        string pluginId,
        string skillsKindName,
        string skillsExtensionPointName)
    {
        lock (_gate)
        {
            var invokeToken = _lifetime.Token;
            var descriptor = TryGetDescriptorLock(pluginId);
            var holdsContribution = _skillsDelivery is not null && _skillsDelivery.HoldsFace(pluginId);
            IReadOnlyList<PluginExtensionEntry> entries;
            List<string> generatorExports;
            if (descriptor is not null && !IsApprovalBlockedLock(pluginId))
            {
                entries = descriptor.Extensions
                    .Where(entry => entry.Kind == skillsKindName)
                    .ToArray();
                generatorExports = _contributions.Registrations
                    .Where(registration => registration.PluginId == pluginId &&
                                           registration.ExtensionPoint == skillsExtensionPointName)
                    .Select(static registration => registration.ExportName)
                    .ToList();
            }
            else
            {
                // Gone or blocked: the whole contribution slot goes, whatever face it had.
                descriptor = null;
                entries = [];
                generatorExports = [];
            }

            return new SkillPassInput(
                invokeToken,
                descriptor,
                entries,
                generatorExports,
                holdsContribution,
                _overlayWorkspaceRoot);
        }
    }

    private IEnumerable<PluginDescriptor> PublishedDescriptorsLock() =>
        _contributions.ActiveDescriptors.Where(IsPluginActiveLock);

    private IEnumerable<PluginDescriptor> DescriptorsForPublicationLock() =>
        IsContributionsEnabledLock(_overlayWorkspaceRoot) ? _descriptors.Where(IsPluginActiveLock) : [];

    private void ReconcileDescriptorsLock() =>
        _contributions.ReconcileDescriptorsLock(_descriptors.Where(item => !IsApprovalBlockedLock(item.Id)),
            id => IsContributionsEnabledLock(_overlayWorkspaceRoot) && IsPluginActiveLock(id));

    private void EnsureContributionEngine()
    {
        if (_skillsDelivery is not null) return;
        var table = new ContributionSlotTable(SkillsContributionKind.ExtensionKind);
        _mcpDelivery = new McpContributionDelivery(
            McpDiscoverContributionKind.ExtensionKind,
            ReplExtensionPointName.McpDiscover,
            () => Volatile.Read(ref _dynamicMcpCoordinator),
            _logger);
        _skillsDelivery = new SkillsContributionDelivery(
            this,
            SkillsContributionKind.ExtensionKind,
            ReplExtensionPointName.Skills,
            table,
            _contributions,
            _skillCatalog,
            _manifestVariables,
            _logger);
        _contributions.Attach([_mcpDelivery, _skillsDelivery, new ToolContributionDelivery(() => _toolCoordinator)]);
    }

    /// <summary>Creates the plugin tool coordinator once per manager. It invokes through the
    /// manager's own extension-point channel, so its describe/cancel semantics match every
    /// other plugin call, and it consults the reserved tool names the runtime configuration
    /// publishes.</summary>
    private void EnsureToolCoordinator()
    {
        if (_toolCoordinator is not null) return;
        _toolCoordinator = new PluginToolCoordinator(
            InvokeExtensionPointAsync,
            () => _reservedToolNames,
            _logger);
    }

    /// <summary>Replaces one plugin's descriptor in the loaded set (a reload re-read it
    /// from disk). Keeps discovery order; an unseen id appends. Called under
    /// <see cref="_gate" />.</summary>
    private void ReplaceDescriptorLock(PluginDescriptor reloaded)
    {
        BumpPluginLifecycleLock(reloaded.Id);
        _descriptorsById[reloaded.Id] = reloaded;
        for (var index = 0; index < _descriptors.Count; index++)
        {
            if (!string.Equals(_descriptors[index].Id, reloaded.Id, StringComparison.Ordinal)) continue;
            _descriptors[index] = reloaded;
            return;
        }

        _descriptors.Add(reloaded);
    }

    /// <summary>Reconciles every approval-driven surface after the approval states
    /// changed (approve, revoke, or a reload whose re-read descriptor changed
    /// classification): rebuilds capability grants and declarative snapshots for the newly
    /// active set, republishes the MCP registry subset and the adjustment snapshot, ships
    /// an upsert reload to every plugin that just became active (its config joins the host
    /// worker set), and a stop to every plugin that just became blocked (its workers and
    /// their dependents close without restart). Callers hold <see cref="_reconcile" />: the
    /// whole pass — state capture, frame construction, frame delivery — is single-flight,
    /// so two approvals/reloads can never interleave their sends and leave the host's
    /// worker set contradicting the kernel's approval state. Nothing here awaits under
    /// <see cref="_gate" />.</summary>
    private async Task ApplyApprovalSnapshotAsync(HashSet<string> previouslyBlocked, PluginDescriptor? previousDescriptor = null)
    {
        BumpGenerationEpoch();
        var activations = new List<(string PluginId, PluginHostConfigPlugin Config, string[] Exports)>();
        var stops = new List<(string PluginId, string[] Exports)>();
        PluginRegistration[] registrySnapshot;
        List<string> transitioningSkillPlugins;
        HashSet<string> transitioningPlugins;
        lock (_gate)
        {
            _capabilityGrants.Clear();
            foreach (var descriptor in _descriptors)
            {
                if (IsApprovalBlockedLock(descriptor.Id)) continue;
                _capabilityGrants[descriptor.Id] = descriptor.Capabilities;
            }

            ReconcileDescriptorsLock();
            var blocked = _approvals.BlockedIdsLock();
            transitioningPlugins = new HashSet<string>(StringComparer.Ordinal);
            // Differential skill reconcile (the former whole-set pass): only plugins
            // whose approval classification actually transitioned reconcile. The face
            // check includes a held contribution slot so a publish-only plugin that
            // just got revoked still loses its published part.
            transitioningSkillPlugins = [];
            foreach (var pluginId in previouslyBlocked.Union(blocked, StringComparer.Ordinal))
            {
                if (previouslyBlocked.Contains(pluginId) == blocked.Contains(pluginId)) continue;
                transitioningPlugins.Add(pluginId);
                BumpPluginLifecycleLock(pluginId);
                if (HasSkillFaceLock(pluginId)) transitioningSkillPlugins.Add(pluginId);
            }
            // Activation configs are assigned over the FULL active set, not just the
            // transitioning plugin: the storage name-collision rule (same-named plugins
            // never silently share a data dir) must hold for post-boot approvals too.
            IReadOnlyList<PluginHostConfigPlugin> activeConfigs = [];
            if (_descriptors.Any(descriptor =>
                    descriptor.Workers.Count > 0 &&
                    !RequiresProcessIsolation(descriptor) &&
                    previouslyBlocked.Contains(descriptor.Id) &&
                    !blocked.Contains(descriptor.Id)))
            {
                activeConfigs = BuildConfig(
                    [.. _descriptors.Where(descriptor => !blocked.Contains(descriptor.Id))]).Plugins;
            }

            foreach (var descriptor in _descriptors)
            {
                var wasBlocked = previouslyBlocked.Contains(descriptor.Id);
                if (wasBlocked == blocked.Contains(descriptor.Id)) continue;
                // Revocation targets the outgoing worker set even if the new declaration
                // removed exports or now requires an unsupported isolation mode.
                var workers = blocked.Contains(descriptor.Id) && previousDescriptor?.Id == descriptor.Id
                    ? previousDescriptor.Workers
                    : descriptor.Workers;
                if (workers.Count == 0) continue;
                var exports = workers
                    .Select(static worker => worker.ExportName)
                    .ToArray();
                if (blocked.Contains(descriptor.Id))
                {
                    stops.Add((descriptor.Id, exports));
                }
                else
                {
                    var plugin = activeConfigs.FirstOrDefault(candidate => candidate.Id == descriptor.Id);
                    if (plugin is not null) activations.Add((descriptor.Id, plugin, exports));
                }
            }

            // The MCP delivery filters its subset from the full snapshot (RegistryWide
            // kinds republish frame-level, unconditionally — a revoked plugin's
            // registration leaves the snapshot and its coordinator-side contributions
            // drop with it); the skills targets stay face-filtered PerPlugin passes.
            registrySnapshot = _contributions.Registrations.ToArray();
        }

        _contributions.PublishRegistryWide(new ContributionFrameInput(registrySnapshot, transitioningPlugins, []));
        UpdateAdjustmentSnapshot();
        if (_skillsDelivery is not null)
            _contributions.ReconcilePlugins(_skillsDelivery.KindName, transitioningSkillPlugins);

        var allDelivered = true;
        foreach (var (pluginId, config, exports) in activations)
            foreach (var exportName in exports)
                allDelivered &= await SendReloadAsync(pluginId, exportName, config).ConfigureAwait(false);
        foreach (var (pluginId, exports) in stops)
            foreach (var exportName in exports)
                allDelivered &= await SendStopAsync(pluginId, exportName).ConfigureAwait(false);

        // Convergence fallback: any frame that could not ship — no live connection, or a
        // send that failed mid-delivery — has no later event that would resend it (an
        // unstarted activation strands an approved plugin; a lost stop leaves revoked
        // workers running), so rebuild the generation; the fresh boot config reflects the
        // approval state. Declarative-only transitions recorded above need no host.
        if ((activations.Count > 0 || stops.Count > 0) && !allDelivered)
        {
            _logger.LogInformation(
                "A plugin approval transition could not ship to the host connection; restarting the plugin host generation.");
            _watcher.RequestRestart();
        }
    }

    public Task<string> ApproveAsync(
        string pluginId,
        CancellationToken cancellationToken,
        string? reviewedFingerprint = null) =>
        ForWorkspace(null).ApproveAsync(pluginId, cancellationToken, reviewedFingerprint);

    public Task<string> RevokeAsync(
        string pluginId,
        CancellationToken cancellationToken) =>
        ForWorkspace(null).RevokeAsync(pluginId, cancellationToken);

    private async Task<string> ApproveForWorkspaceAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken,
        string? reviewedFingerprint)
    {
        var target = await EnsureWorkspaceHostReadyAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
        var message = await target.ApproveOwnAsync(pluginId, cancellationToken, reviewedFingerprint)
            .ConfigureAwait(false);
        await SyncApprovalChangeAcrossHostsAsync(target, cancellationToken).ConfigureAwait(false);
        return message;
    }

    private async Task<string> RevokeForWorkspaceAsync(
        string pluginId,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var target = await EnsureWorkspaceHostReadyAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
        var message = await target.RevokeOwnAsync(pluginId, cancellationToken).ConfigureAwait(false);
        await SyncApprovalChangeAcrossHostsAsync(target, cancellationToken).ConfigureAwait(false);
        return message;
    }

    private async Task SyncApprovalChangeAcrossHostsAsync(
        PluginHostManager target,
        CancellationToken cancellationToken)
    {
        if (_overlayWorkspaceRoot is not null) return;
        if (!ReferenceEquals(target, this))
            await ReloadApprovalsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var overlay in SnapshotOverlayHosts())
        {
            if (!ReferenceEquals(overlay, target))
                await overlay.ReloadApprovalsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<string> ApproveOwnAsync(
        string pluginId,
        CancellationToken cancellationToken,
        string? reviewedFingerprint) =>
        _approvals.ApproveAsync(pluginId, cancellationToken, reviewedFingerprint);

    private Task<string> RevokeOwnAsync(string pluginId, CancellationToken cancellationToken) =>
        _approvals.RevokeAsync(pluginId, cancellationToken);

    private Task ReloadApprovalsAsync(CancellationToken cancellationToken) =>
        _approvals.ReloadApprovalFileAsync(cancellationToken);

    public IReadOnlyList<PluginApprovalInfo> ListPluginApprovals() => _approvals.ListPluginApprovals();

    internal PluginDeclarationReview? ReviewDeclaration(string pluginId) =>
        ForWorkspace(null).ReviewDeclaration(pluginId);

    private PluginDeclarationReview? ReviewOwnDeclaration(string pluginId) =>
        _approvals.ReviewDeclaration(pluginId);

    private readonly ITempRootPath? _tempRoot;

    private string WriteConfigFile(IReadOnlyList<PluginDescriptor> plugins)
    {
        var config = BuildConfig(plugins);
        var json = JsonSerializer.Serialize(config, PluginHostJsonContext.Default.PluginHostConfigFile);
        var tempDirectory = _tempRoot is not null
            ? ApplicationPaths.EnsureTempRoot(_tempRoot)
            : Directory.CreateDirectory(Path.Combine(_pluginDataRoot, ".host-config")).FullName;
        var path = Path.Combine(tempDirectory, $"mc-plugins-{Guid.NewGuid():N}.json");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(json));
        }

        return path;
    }

    /// <summary>Builds the host config for one plugin set. A plugin's config carries the full
    /// replacement surface (permissions, workers, dependencies, storage) so a reload can ship a
    /// single plugin's new config to the host without rewriting the shared file. Workspace overlay
    /// hosts isolate every plugin's storage under the workspace plugin data root and suppress
    /// inherited global triggers so global plugins never write concurrently to shared storage or
    /// fire duplicate background triggers across workspaces.</summary>
    internal bool HasEnabledWorkspacePlugins
    {
        get
        {
            lock (_gate)
            {
                return _descriptors.Any(static descriptor => descriptor.Scope == PluginScope.Workspace);
            }
        }
    }

    internal PluginHostConfigFile BuildConfig(IReadOnlyList<PluginDescriptor> plugins)
    {
        var storageRoot = _workspacePluginDataRoot ?? _pluginDataRoot;
        var storageDirs = PluginStoragePaths.Assign(
            storageRoot,
            plugins.Select(static descriptor =>
                string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.Id : descriptor.Name));
        var configured = plugins
            .Where(descriptor => !_approvals.IsApprovalBlocked(descriptor.Id))
            .Select(descriptor =>
            {
                var identity = string.IsNullOrWhiteSpace(descriptor.Name) ? descriptor.Id : descriptor.Name;
                var dataDir = storageDirs[identity];
                if (dataDir is null)
                {
                    _logger.LogError(
                        "Plugin '{PluginId}' storage directory collides with another plugin; " +
                        "it starts without plugin storage.",
                        descriptor.Id);
                }
                return new PluginHostConfigPlugin(
                    descriptor.Id,
                    descriptor.RootDirectory,
                    [
                        .. descriptor.Workers
                            .Select(worker => new PluginHostConfigWorker(
                                worker.ExportName,
                                worker.EntryUrl,
                                SpecifierOf(descriptor, worker.ExportName),
                                StaticExtensions(descriptor, worker.ExportName)))
                    ],
                    ToConfigPermissions(descriptor.Permissions),
                    descriptor.Dependencies.ToArray(),
                    dataDir is null ? null : new PluginHostConfigStorage(dataDir),
                    TriggerConfigs(descriptor));
            })
            .ToArray();
        return new PluginHostConfigFile(configured, storageRoot, ReadIdleGraceMs());
    }

    private static string[] StaticExtensions(PluginDescriptor descriptor, string export)
    {
        // Unverified dynamic registrations and actor contracts still require a startup handshake.
        if (!descriptor.IsBuiltIn || descriptor.Triggers.Count != 0 || descriptor.AgentHooks.Count != 0)
            return [];
        return [.. descriptor.Extensions.Where(entry =>
                entry.Data.ValueKind == JsonValueKind.Object &&
                entry.Data.TryGetProperty("provider", out var provider) &&
                provider.ValueKind == JsonValueKind.String && provider.GetString() == export)
            .Select(entry => ContributionKindCatalog.ByExtensionKind(entry.Kind)?.ExtensionPointName)
            .OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Wire form of a plugin's triggers (ADR 0036): watch paths already
    /// kernel-expanded; the host only listens on what it was given. Inherited global plugins
    /// run their triggers once on the global host, not duplicated per workspace overlay.</summary>
    private IReadOnlyList<PluginHostConfigTrigger> TriggerConfigs(PluginDescriptor descriptor)
    {
        if (descriptor.Triggers.Count == 0) return [];
        if (_overlayWorkspaceRoot is not null && descriptor.Scope != PluginScope.Workspace) return [];
        return descriptor.Triggers
            .Select(trigger => new PluginHostConfigTrigger(
                trigger.Name,
                trigger.Kind,
                PluginTrigger.ActionName(trigger.Action),
                trigger.WatchPaths.Count == 0 ? null : trigger.WatchPaths,
                trigger.Depth,
                trigger.CronExpression,
                trigger.IntervalSeconds))
            .ToArray();
    }

    /// <summary>Canonical interop specifier of one worker entrypoint: `&lt;name&gt;/&lt;entrypoint&gt;`.</summary>
    private static string SpecifierOf(PluginDescriptor descriptor, string exportName)
    {
        return $"{descriptor.Name}/{exportName}";
    }

    private static PluginHostConfigPermissions ToConfigPermissions(PluginPermissionGrants permissions)
    {
        return new PluginHostConfigPermissions(
            ToGrant(permissions.Env),
            ToGrant(permissions.Net),
            ToGrant(permissions.Read),
            ToGrant(permissions.Write),
            ToGrant(permissions.Run),
            ToGrant(permissions.Ffi),
            ToGrant(permissions.Sys),
            ToGrant(permissions.Import));
    }

    private static JsonElement ToGrant(PluginPermissionGrant grant)
    {
        return grant.AllowAll
            ? JsonSerializer.SerializeToElement(true, PluginHostJsonContext.Default.Boolean)
            : JsonSerializer.SerializeToElement([.. grant.Values], PluginHostJsonContext.Default.StringArray);
    }

    internal void HandleHostMessage(string text) => _connection.HandleMessage(System.Text.Encoding.UTF8.GetBytes(text), DispatchHostMessage);

    internal void HandleHostBinaryMessage(byte[] bytes) => _connection.HandleBinaryMessage(bytes);

    private async Task ReplyCapabilityOverloadedAsync(WebSocket socket, ReplEnvelope reply)
    {
        try
        {
            await SendCapabilityReplyAsync(socket, reply, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or WebSocketException or IOException)
        {
        }
    }

    private void DispatchHostMessage(ReplEnvelope envelope)
    {
        switch (envelope.Type)
        {
            case ReplMessageType.CapabilityInvoke:
                if (_connection.Socket is { } socket &&
                    !_capabilityWriter.TryWrite(new PluginCapabilityInvocation(socket, envelope, _lifetime.Token, this,
                        Interlocked.Increment(ref _pluginLifecycleCounter))))
                {
                    _logger.LogWarning(
                        "Rejecting plugin capability request '{CorrelationId}' because the capability queue is saturated.",
                        envelope.CorrelationId);
                    if (envelope.CorrelationId is { } correlationId)
                    {
                        var reply = new ReplEnvelope(
                            EnvelopeVersion,
                            ReplMessageType.CapabilityError,
                            correlationId,
                            JsonSerializer.SerializeToElement(
                                new BusErrorPayload("capability_overloaded", "The kernel capability queue is saturated."),
                                ReplControlJsonContext.Default.BusErrorPayload));
                        _ = ReplyCapabilityOverloadedAsync(socket, reply);
                    }
                }
                break;
            case ReplMessageType.ExtensionRegistry:
                UpdateRegistry(ParsePayload<ExtensionRegistryPayload>(envelope));
                break;
            case ReplMessageType.PluginTrigger:
                HandlePluginTrigger(ParsePayload<PluginTriggerPayload>(envelope));
                break;
            case ReplMessageType.HostReplSpawned:
                RegisterHostRepl(ParsePayload<HostReplSpawnedPayload>(envelope));
                break;
            case ReplMessageType.HostReplExited:
                UnregisterHostRepl(ParsePayload<HostReplExitedPayload>(envelope));
                break;
        }
    }

    /// <summary>
    ///     Registers a REPL process the plugin host derived (ADR 0020): the pid becomes a
    ///     session-owned control-channel identity and a broker-scoped permission subject, the
    ///     same registration effect a kernel-derived REPL has at spawn. The host connection is
    ///     already authenticated as a trusted host (the <c>control.hello</c> host handshake), and
    ///     like every other host message this report carries no host id.
    /// </summary>
    private void RegisterHostRepl(HostReplSpawnedPayload? payload)
    {
        if (payload is null ||
            payload.Pid <= 0 ||
            string.IsNullOrWhiteSpace(payload.SessionId))
        {
            _logger.LogWarning(
                "Ignored a malformed host REPL spawned report (session '{SessionId}', pid {Pid}).",
                payload?.SessionId,
                payload?.Pid);
            return;
        }

        if (_replPolicies.TryGetValue(payload.SessionId, out var policy))
            _logger.LogDebug(
                "Host-derived REPL for session '{SessionId}' generation {Generation} registered with pid {Pid}.",
                payload.SessionId,
                payload.Generation,
                payload.Pid);
        else
        {
            // Explicit downgrade: no kernel path cached a policy for this session (the esbuild-
            // wasm resolution failed at session start, or a non-kernel session was derived).
            // Registering the empty default policy denies every REPL permission request by
            // default — a deliberate, surfaced fallback, never a silent one. The kernel must
            // compute and pre-cache the policy before the host derives the REPL (ADR 0020).
            policy = EffectivePolicy.Default;
            _logger.LogWarning(
                "No effective REPL policy is cached for session '{SessionId}'; " +
                "registered the host-derived REPL pid {Pid} with the default policy. " +
                "The kernel must compute and pre-cache the REPL policy before the host derives it (ADR 0020).",
                payload.SessionId,
                payload.Pid);
        }

        _sessionRegistry.Register(payload.Pid, payload.SessionId);
        _broker?.RegisterPolicy(payload.Pid, policy);
        _hostReplSessions[payload.Pid] = payload.SessionId;
        _logger.LogInformation(
            "Plugin host reported a REPL process for session '{SessionId}' generation {Generation} with pid {Pid}.",
            payload.SessionId,
            payload.Generation,
            payload.Pid);
        _connection.CompleteDeriveSpawned(payload);
    }

    /// <summary>Releases the pid-scoped identity and broker policy of a host-derived REPL that
    /// exited (ADR 0020). Idempotent: the pid may already have been unregistered by another
    /// path.</summary>
    private void UnregisterHostRepl(HostReplExitedPayload? payload)
    {
        if (payload is null ||
            payload.Pid <= 0 ||
            string.IsNullOrWhiteSpace(payload.SessionId))
        {
            _logger.LogWarning(
                "Ignored a malformed host REPL exited report (session '{SessionId}', pid {Pid}).",
                payload?.SessionId,
                payload?.Pid);
            return;
        }

        _hostReplSessions.TryRemove(payload.Pid, out _);
        _sessionRegistry.Unregister(payload.Pid);
        _broker?.UnregisterProcess(payload.Pid);
        _logger.LogDebug(
            "Plugin host reported a REPL process exit for session '{SessionId}' generation {Generation} " +
            "with pid {Pid}{Failure}.",
            payload.SessionId,
            payload.Generation,
            payload.Pid,
            payload.Failure is { } failure ? $" ({failure})" : string.Empty);
    }

    /// <summary>Releases the registrations of every host-derived REPL still tracked when the host
    /// connection ends without a matching <c>host.repl.exited</c> report — a crashed, killed, or
    /// silently disconnected host never drains its children, so the pids would otherwise leak their
    /// session identity and broker policy forever. Complements the normal exited path: pids the
    /// host already reported as exited are simply absent here, and a later
    /// <see cref="UnregisterHostRepl"/> for a pid already released is idempotent. The session-keyed
    /// policy cache is deliberately untouched: it is kernel-owned and cleared on session close, so a
    /// reconnecting host re-registers the pid with the same cached policy.</summary>
    private void ReleaseHostReplRegistrations()
    {
        lock (_gate) _publishedPermissions.Clear();
        InvalidateAllRelays("host_disconnected");
        foreach (var pid in _hostReplSessions.Keys)
        {
            if (!_hostReplSessions.TryRemove(pid, out var sessionId)) continue;
            _sessionRegistry.Unregister(pid);
            _broker?.UnregisterProcess(pid);
            _logger.LogWarning(
                "Released the host-derived REPL registration for session '{SessionId}' (pid {Pid}) " +
                "after the plugin host disconnected without reporting its exit.",
                sessionId,
                pid);
        }
    }

    /// <summary>Replaces one plugin's capability grants (the kernel-parsed manifest
    /// snapshot is the authority; this seam also lets tests drive the gate without a
    /// real manifest scan).</summary>
    internal void SetCapabilityGrants(string pluginId, IReadOnlyList<string> capabilities)
    {
        lock (_gate)
        {
            _capabilityGrants[pluginId] = capabilities;
        }
    }

    /// <summary>Whether the plugin declared this capability in its manifest. Grants come
    /// from the kernel-parsed manifest snapshot, never from the host connection. The
    /// approval gate is re-checked here as depth: grants are rebuilt per reconcile, and a
    /// call racing a revoke must not slip through the microsecond between the state flip
    /// and the grant clear.</summary>
    internal string? GetPluginWorkspaceRoot(string pluginId)
    {
        lock (_gate)
        {
            var descriptor = TryGetDescriptorLock(pluginId);
            return descriptor is { Scope: PluginScope.Workspace } ? descriptor.WorkspaceRoot : null;
        }
    }

    internal bool IsCapabilityGranted(string pluginId, string capability)
    {
        lock (_gate)
        {
            return IsPluginActiveLock(pluginId) &&
                   _capabilityGrants.TryGetValue(pluginId, out var grants) &&
                   grants.Contains(capability);
        }
    }

    private void UpdateRegistry(ExtensionRegistryPayload? payload)
    {
        if (payload is null) return;

        ContributionFrameInput frame;
        lock (_gate)
        {
            _httpGateway = payload.HttpGateway;
            frame = _contributions.ApplyRegistryLock(payload, DescriptorsForPublicationLock(), IsApprovalBlockedLock);
            ObservePluginReloadEpochsLock(payload.ReloadEpochs);
        }

        _logger.LogInformation(
            "Plugin host registered {Count} extension point(s) across {PluginCount} plugin(s).",
            frame.Registrations.Count, payload.Plugins.Count);
        RegistryChanges.Writer.TryWrite(frame.Registrations.ToArray());
        _contributions.OnRegistryFrame(frame);
        CompleteInitialRegistryApplied();
        BumpGenerationEpoch();

        ModelProvidersChanged?.Invoke();
    }

    /// <summary>Whether a plugin currently has any skill surface to reconcile: declared
    /// Skills entries, a live Skills export, or a held contribution slot (the publish-only
    /// form — the held-slot clause reads the skills delivery's slot table). Called under
    /// <see cref="_gate"/>.</summary>
    private bool HasSkillFaceLock(string pluginId)
    {
        if (_skillsDelivery is { } skills && skills.HoldsFace(pluginId)) return true;
        if (_contributions.Registrations.Any(registration =>
                registration.PluginId == pluginId &&
                registration.ExtensionPoint == ReplExtensionPointName.Skills))
            return true;
        return TryGetDescriptorLock(pluginId) is { } descriptor &&
               descriptor.Extensions.Any(static entry =>
                   SkillsContributionKind.Instance.OwnsExtensionKind(entry.Kind));
    }

    /// <summary>A trigger fired on the host (ADR 0036): re-run the named plugin's MCP
    /// discovery over the current local state (a forced republish — the trigger's
    /// semantics are exactly "re-run this plugin", even though its registration records
    /// are unchanged; the rest of the registry keeps its contributions) and reconcile
    /// only that plugin's skills. Pure runtime — no worker wake.</summary>
    private void HandlePluginTrigger(PluginTriggerPayload? payload)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.PluginId)) return;
        if (McpRegistrationsSnapshot().Length == 0 && _skillCatalog is null) return;
        _logger.LogInformation(
            "Plugin '{PluginId}' trigger '{Trigger}' fired; re-running its MCP discovery.",
            payload.PluginId,
            payload.Trigger);
        ForceRediscoverPlugin(payload.PluginId);
    }

    /// <summary>The merged registry's full <c>McpDiscover</c> registration set (worker
    /// registrations plus manifest-declared entries).</summary>
    private PluginRegistration[] McpRegistrationsSnapshot()
    {
        lock (_gate)
        {
            return _contributions.Registrations
                .Where(static registration => registration.ExtensionPoint == ReplExtensionPointName.McpDiscover)
                .ToArray();
        }
    }

    /// <summary>Re-runs one plugin's MCP discovery and skill reconcile: the forced
    /// publish form (a trigger or a watched reload) re-runs the plugin's discovery even
    /// though its registration records are unchanged, because its exports may return
    /// different results; the plain differential paths alone would see "no
    /// change".</summary>
    private void ForceRediscoverPlugin(string pluginId)
    {
        IReadOnlyList<PluginRegistration> snapshot;
        lock (_gate) snapshot = _contributions.Registrations;
        _contributions.ForceRediscovery(pluginId, snapshot);
    }

    /// <summary>Clears every plugin contribution (manager disposal). The last catalog
    /// state for the plugins outlives nothing: generated skills die with the host process
    /// and declarative roots are re-contributed by the next generation's start.</summary>
    private void ClearSkillContributions()
    {
        if (_skillCatalog is null || _skillsDelivery is not { } skills) return;
        lock (_gate)
        {
            foreach (var pluginId in skills.ClearAll())
                _skillCatalog.RemovePluginSkillContribution(pluginId, _overlayWorkspaceRoot);
        }
    }

    /// <summary>The effective policy of one plugin's process-launch scope: the plugin's
    /// declared (approval-gated, ADR 0037) grants rendered as a policy, so every child the
    /// kernel starts on that plugin's behalf — its declared MCP server children — is judged
    /// and configured by the permission module instead of launching unchecked. Only the kinds
    /// the kernel-side launch consumes are carried: <c>run</c> (the stdio command gate) and
    /// <c>env</c> (the child environment); the remaining kinds shape the worker's Deno shell,
    /// which the plugin host enforces. An absent grant leaves the kind unrestricted — the same
    /// default the run gate applies everywhere (ADR 0018 §7 decision 2). Callers hold
    /// <see cref="_gate"/>.</summary>
    private EffectivePolicy? PluginScopePolicy(string pluginId)
    {
        var descriptor = TryGetDescriptorLock(pluginId);
        if (descriptor is null) return null;

        var run = descriptor.Permissions.Run;
        var env = descriptor.Permissions.Env;
        return new EffectivePolicy(
            new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Run] = new()
                {
                    AllowAll = run.AllowAll,
                    Allow = ResolvePluginRunGrantValues(descriptor.RootDirectory, run.Values)
                },
                [PermissionKind.Env] = new()
                {
                    AllowAll = env.AllowAll,
                    Allow = env.Values
                }
            },
            _manifestVariables ?? new VariableTable(new EmptyPluginScopeVariableSource()));
    }

    /// <summary>Run grant values as the launch gate compares them. Deno resolves a
    /// rooted-relative run grant against the worker's working directory — the plugin root —
    /// so the kernel-side gate resolves the same way; bare command names and absolute paths
    /// are compared as declared.</summary>
    private static IReadOnlyList<string> ResolvePluginRunGrantValues(
        string pluginRoot,
        IReadOnlyList<string> values)
    {
        var resolved = new List<string>(values.Count);
        foreach (var value in values)
        {
            if (value.Length == 0) continue;
            resolved.Add(
                value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("../", StringComparison.Ordinal)
                    ? Path.GetFullPath(Path.Combine(pluginRoot, value))
                    : value);
        }

        return resolved;
    }

    /// <summary>Whether the owning plugin's launch policy admits the server's child command.
    /// Only stdio servers start a child — an HTTP server is remote and needs no process grant.
    /// A server whose owning scope has no policy is unrestricted, the run gate's default.</summary>
    private static bool ServerCommandPermitted(McpServerDefinition definition, EffectivePolicy? scopePolicy)
    {
        if (definition.Transport is not StdioMcpTransportDefinition stdio) return true;
        if (scopePolicy is not { } launchPolicy) return true;
        return RunGrant.Allows(launchPolicy, stdio.Command);
    }

    private void RecordServerPolicies(
        IReadOnlyList<McpServerDefinition> definitions,
        EffectivePolicy? scopePolicy,
        string? ownerWorkspaceRoot)
    {
        if (scopePolicy is null) return;
        foreach (var definition in definitions)
        {
            if (definition.Transport is not StdioMcpTransportDefinition) continue;
            _mcpServerPolicies[new McpGenerationKey(definition.Id, ownerWorkspaceRoot)] = scopePolicy;
        }
    }

    private sealed class EmptyPluginScopeVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }

    private async Task<PluginMcpDiscoveryResult> DiscoverDynamicMcpAsync(
        PluginRegistration registration,
        CancellationToken cancellationToken)
    {
        if (registration.ExportName == ManifestExportName)
        {
            // Manifest-declared entries have no worker: the kernel-parsed manifest
            // snapshot is the discovery result. Failures here keep the previous
            // contribution active (the same sticky-last-good semantics as handlers).
            return DiscoverManifestMcpAsync(registration);
        }

        // The owning scope's launch policy is captured with the discovery: every definition
        // this discovery produces is judged against the declaring plugin's run grant and
        // carries the policy into its generation (rendered again at child spawn).
        EffectivePolicy? scopePolicy;
        lock (_gate)
        {
            scopePolicy = PluginScopePolicy(registration.PluginId);
        }

        var request = JsonSerializer.SerializeToElement(
            new DiscoverContextPayload("registry_update"),
            ReplControlJsonContext.Default.DiscoverContextPayload);
        var outcome = await InvokeExtensionPointAsync(
                registration.PluginId,
                registration.ExportName,
                ReplExtensionPointName.McpDiscover,
                request,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome.IsError) return PluginMcpDiscoveryResult.Failed(outcome.Code);
        if (outcome.Value is not { ValueKind: JsonValueKind.Array } array)
            return PluginMcpDiscoveryResult.Failed("invalid_discovery_result");

        var ownerWorkspaceRoot = GetPluginWorkspaceRoot(registration.PluginId);
        var effectiveVariables = ownerWorkspaceRoot is not null
            ? _manifestVariables?.WithWorkspace(ownerWorkspaceRoot)
            : _manifestVariables;
        var definitions = new List<McpServerDefinition>();
        foreach (var item in array.EnumerateArray())
        {
            if (!McpDiscoverContributionKind.TryToDefinition(
                    registration.PluginId,
                    item,
                    effectiveVariables,
                    out var definition))
                return PluginMcpDiscoveryResult.Failed("invalid_server_definition");

            if (!ServerCommandPermitted(definition, scopePolicy))
                return PluginMcpDiscoveryResult.Failed("server_command_not_permitted");

            definitions.Add(definition);
        }

        RecordServerPolicies(definitions, scopePolicy, ownerWorkspaceRoot);
        return PluginMcpDiscoveryResult.Success(definitions);
    }

    /// <summary>Parses one plugin's declarative MCP contributions — the manifest's
    /// <c>mcp.discover</c> entries plus its <c>mcp.json</c> data file (ADR 0033) — with
    /// the same merge rules the coordinator applies across plugins: identical ids with
    /// identical generation keys deduplicate; identical ids with different keys fail the
    /// discovery (the sticky-last-good rule then keeps the previous contribution active).
    /// The per-entry validation granularity is the discovery-time manifest branch's own
    /// (one invalid entry fails the whole discovery); the contract's load-time
    /// interpretation deliberately does not absorb it.</summary>
    internal PluginMcpDiscoveryResult DiscoverManifestMcpAsync(PluginRegistration registration)
    {
        IReadOnlyList<PluginExtensionEntry> entries;
        IReadOnlyList<McpServerDefinition> fileServers;
        EffectivePolicy? scopePolicy;
        lock (_gate)
        {
            if (!_contributions.TryGetDeclarationLock(McpDiscoverContributionKind.ExtensionKind, registration.PluginId,
                    out var recorded, out var declaration))
                return PluginMcpDiscoveryResult.Failed("unknown_manifest_plugin");
            if (declaration is { PluginLevelError: not null })
                return PluginMcpDiscoveryResult.Failed("invalid_data_file");
            entries = recorded ?? [];
            fileServers = declaration is null
                ? []
                : ContributionDescriptorUnwrap.McpServers(declaration.Descriptors);
            // The declaring plugin's launch policy is captured with the manifest snapshot it
            // authorizes (ADR 0037): its stdio servers are judged against it here and carry it
            // into their generations.
            scopePolicy = PluginScopePolicy(registration.PluginId);
        }

        var ownerWorkspaceRoot = GetPluginWorkspaceRoot(registration.PluginId);
        var effectiveVariables = ownerWorkspaceRoot is not null
            ? _manifestVariables?.WithWorkspace(ownerWorkspaceRoot)
            : _manifestVariables;
        var definitions = new List<McpServerDefinition>();
        foreach (var entry in entries)
        {
            if (!McpDiscoverContributionKind.Instance.OwnsExtensionKind(entry.Kind)) continue;
            if (!McpDiscoverContributionKind.TryToDefinition(
                    registration.PluginId,
                    entry.Data,
                    effectiveVariables,
                    out var definition))
                return PluginMcpDiscoveryResult.Failed("invalid_server_definition");

            if (!ServerCommandPermitted(definition, scopePolicy))
                return PluginMcpDiscoveryResult.Failed("server_command_not_permitted");

            definitions.Add(definition);
        }

        foreach (var fileServer in fileServers)
        {
            var existing = definitions.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, fileServer.Id, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (string.Equals(existing.GenerationKey, fileServer.GenerationKey, StringComparison.Ordinal))
                    continue;

                return PluginMcpDiscoveryResult.Failed("conflicting_server_definition");
            }

            if (!ServerCommandPermitted(fileServer, scopePolicy))
                return PluginMcpDiscoveryResult.Failed("server_command_not_permitted");

            definitions.Add(fileServer);
        }

        RecordServerPolicies(definitions, scopePolicy, ownerWorkspaceRoot);
        return PluginMcpDiscoveryResult.Success(definitions);
    }

    private Task<McpServerGeneration> CreateDynamicMcpGenerationAsync(
        McpServerDefinition definition,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var reservedNames = _reservedToolNames;

        // Each workspace-bound or roots-enabled connection gets a constant single-root source
        // for its owning workspace so roots/list is consistent from handshake through runtime.
        IMcpWorkspaceRootsSource? rootsSource = definition.RootsEnabled
            ? (workspaceRoot is { Length: > 0 }
                ? new FixedMcpWorkspaceRootsSource(workspaceRoot)
                : _workspaceRootsSource)
            : null;
        if (!_mcpServerPolicies.TryGetValue(new McpGenerationKey(definition.Id, workspaceRoot), out var scopePolicy))
            _mcpServerPolicies.TryGetValue(new McpGenerationKey(definition.Id, null), out scopePolicy);
        return McpServerGeneration.CreateAsync(
            definition,
            _loggerFactory,
            _timeProvider,
            cancellationToken,
            null,
            reservedNames,
            rootsSource,
            _elicitationPresenter,
            _adjustmentChain,
            policy: scopePolicy);
    }

}
