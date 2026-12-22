using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Prompts;
using Maieutics.Providers;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Plugins;
using Maieutics.Providers.Probing;
using Maieutics.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Maieutics.Configuration;

internal sealed class MaieuticsRuntimeConfiguration :
    IMaieuticsRuntimeConfiguration,
    IMaieuticsMcpController,
    IMcpResourceCatalogSource,
    IMcpPromptServerSource,
    IPermissionLayerSource,
    IAsyncDisposable
{
    private const string TerminalShellCapability = "Shell";
    private const int AutomaticOverrideCapacity = 8;

    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReloadDrainTimeout = TimeSpan.FromSeconds(10);
    private readonly IReadOnlyList<AIFunction> _builtInTools;
    private readonly IConfiguration _configuration;
    private readonly MaieuticsConfigurationFile _configurationFile;

    private readonly ConcurrentDictionary<string, CachedDiscovery> _discoveryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyDictionary<string, IConfiguredChatClientFactory> _factories;
    private readonly MaieuticsConfigurationFileErrors _fileErrors;
    private readonly Lock _gate = new();
    private readonly Lock _initializationGate = new();
    private readonly ILogger<MaieuticsRuntimeConfiguration> _logger;
    private PluginHostManager? _pluginHosts;

    // The bounded channel is only an edge trigger. reloadRequest remains authoritative when duplicate
    // notifications coalesce while the single reader is already processing an earlier request.
    private readonly Channel<byte> _reloadSignals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private readonly List<Task> _retiredGenerations = [];
    private readonly TerminalFunctions _terminalFunctions;
    private readonly WebFetchFunctions _webFetchFunctions;
    private readonly IdeToolFamily? _ideTools;
    private long _completedReloadAttempt;
    private long _completedReloadRequest;
    private RuntimeSnapshot? _current;
    private int _disposed;
    private IDisposable? _fileErrorSubscription;
    private IDisposable? _chatGptAuthSubscription;
    private Task? _initialization;
    private MaieuticsConfigurationReloadInfo? _lastReload;
    private long _reloadAttempt;
    private long _reloadRequest;
    private Task _reloadLoop = Task.CompletedTask;
    private TaskCompletionSource _reloadCompletionSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _profileChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _reloadSubscription;
    private ProfileOverride? _sessionOverride;
    private PermissionPreset? _permissionPresetOverride;

    // Registered automatic profiles referenced by explicit acquisition (session overrides), keyed
    // by selector in registration order. Distinct from _sessionOverride on purpose: process
    // selection changes must not retire an entry a session still references, and an eviction
    // must not change the process selection. The bound matches the session manager's live
    // capacity: worst case one distinct selector per live session; beyond it the oldest entry
    // evicts and its session falls back to the process selection (logged).
    private readonly Dictionary<string, AutomaticProfileOverride> _automaticOverrides =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> _automaticOverrideOrder = [];

    private readonly PermissionOverrideRegistry? _permissionOverrides;
    private readonly EndpointProbeStore? _endpointProbes;
    private readonly ChatGptAuthService? _chatGptAuth;

    /// <summary>The approval gate and policy every run profile carries, or null when the
    /// composition root supplied none (tests, headless embeddings). Null preserves the
    /// pre-gate behavior exactly: every tool call executes without asking. Replaced on an
    /// accepted configuration reload; runs keep the policy they acquired.</summary>
    private AgentToolApprovalOptions? _toolApproval;

    private readonly IAgentToolApprovalGate? _toolApprovalGate;
    private readonly AgentToolApprovalMemory? _toolApprovalMemory;
    private readonly Frontend.ToolApprovalWaitTimeout? _toolApprovalWaitTimeout;
    private readonly Processes.IProcessSandboxPolicy _processSandbox;

    public MaieuticsRuntimeConfiguration(
        IConfiguration configuration,
        MaieuticsConfigurationFile configurationFile,
        MaieuticsConfigurationFileErrors fileErrors,
        IEnumerable<IConfiguredChatClientFactory> factories,
        IReadOnlyList<AIFunction> builtInTools,
        TerminalFunctions terminalFunctions,
        WebFetchFunctions webFetchFunctions,
        Processes.IProcessSandboxPolicy processSandbox,
        ILogger<MaieuticsRuntimeConfiguration> logger,
        PermissionOverrideRegistry? permissionOverrides = null,
        IdeToolFamily? ideTools = null,
        IAgentToolApprovalGate? toolApprovalGate = null,
        AgentToolApprovalMemory? toolApprovalMemory = null,
        EndpointProbeStore? endpointProbes = null,
        Frontend.ToolApprovalWaitTimeout? toolApprovalWaitTimeout = null,
        ChatGptAuthService? chatGptAuth = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _configurationFile = configurationFile ?? throw new ArgumentNullException(nameof(configurationFile));
        _fileErrors = fileErrors ?? throw new ArgumentNullException(nameof(fileErrors));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _permissionOverrides = permissionOverrides;
        _endpointProbes = endpointProbes;
        _chatGptAuth = chatGptAuth;
        _factories = CreateFactoryRegistry(factories);
        _builtInTools = builtInTools ?? throw new ArgumentNullException(nameof(builtInTools));
        _terminalFunctions = terminalFunctions ?? throw new ArgumentNullException(nameof(terminalFunctions));
        _webFetchFunctions = webFetchFunctions ?? throw new ArgumentNullException(nameof(webFetchFunctions));
        _processSandbox = processSandbox ?? throw new ArgumentNullException(nameof(processSandbox));
        _ideTools = ideTools;
        _toolApprovalGate = toolApprovalGate;
        _toolApprovalMemory = toolApprovalMemory;
        _toolApprovalWaitTimeout = toolApprovalWaitTimeout;
        _toolApproval = CreateApprovalOptions();

        CreateCandidate();

        logger.LogInformation(
            "Using Maieutics configuration file {ConfigurationPath} selected from {ConfigurationSource}.",
            configurationFile.Path ?? "(none)",
            configurationFile.Source);
    }

    internal long ReloadAttempt => Interlocked.Read(ref _reloadAttempt);

    /// <summary>Builds the approval options one run profile carries, or null when the
    /// composition root registered no gate.</summary>
    private AgentToolApprovalOptions? CreateApprovalOptions()
    {
        return _toolApprovalGate is null
            ? null
            : new AgentToolApprovalOptions
            {
                Gate = _toolApprovalGate,
                Policy = CreateApprovalPolicy(),
                Memory = _toolApprovalMemory,
            };
    }

    /// <summary>Builds the approval policy from configuration. The default posture is the
    /// useful one: a tool its producer declared destructive asks, and the name list is empty
    /// unless configured, so enabling the gate changes nothing for tools that declare nothing.
    /// The section is read on every candidate build, which makes a policy edit an applied
    /// reload rather than a silently equivalent one.</summary>
    private AgentToolApprovalPolicy CreateApprovalPolicy()
    {
        const string section = "Maieutics:Agent:ToolApproval";
        var configured = _configuration.GetSection($"{section}:Require").Get<string[]>();
        return new AgentToolApprovalPolicy
        {
            Require = configured is { Length: > 0 } names
                ? [.. names.Where(static name => !string.IsNullOrWhiteSpace(name))]
                : [],
            RequireForDestructive = _configuration.GetValue($"{section}:RequireForDestructive", true),
            RequireForMutating = _configuration.GetValue($"{section}:RequireForMutating", false),
            ExemptReadOnly = _configuration.GetValue($"{section}:ExemptReadOnly", true),
        };
    }

    /// <summary>The approval-relevant configuration in value form, so an edit to any of it
    /// makes <c>HasSameConfiguration</c> false and the reload publishes the new policy.</summary>
    private string ComputeToolApprovalFingerprint()
    {
        var policy = CreateApprovalPolicy();
        return string.Join('\n', policy.Require) +
               $"\n{policy.RequireForDestructive}|{policy.RequireForMutating}|{policy.ExemptReadOnly}|" +
               Frontend.ToolApprovalWaitTimeout.Read(_configuration).Ticks;
    }

    /// <summary>Every built-in tool name plus the capability-gated terminal tool names and
    /// the connection-gated IDE tool names (ADR 0042 decision 9). MCP and plugin tools must
    /// never collide with these even while the gated families are hidden from a run.</summary>
    internal HashSet<string> ReservedToolNames =>
    [
        "set_task_title",
        AgentRequestFunctions.RequestToolName,
        AgentRequestFunctions.ListToolName,
        AgentRequestFunctions.AnswerToolName,
        .. _builtInTools.Select(static function => function.Name),
        .. _terminalFunctions.Functions.Select(static function => function.Name),
        .. _webFetchFunctions.Functions.Select(static function => function.Name),
        .. _ideTools?.Tools.Select(static function => function.Name) ?? []
    ];

    internal long CompletedReloadAttempt => Interlocked.Read(ref _completedReloadAttempt);

    internal long ReloadRequest => Interlocked.Read(ref _reloadRequest);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await ObserveInitializationAsync().ConfigureAwait(false);
            await WaitForReloadDrainAsync().ConfigureAwait(false);
            return;
        }

        _reloadSubscription?.Dispose();
        _fileErrorSubscription?.Dispose();
        _chatGptAuthSubscription?.Dispose();
        lock (_gate)
        {
            _reloadSignals.Writer.TryComplete();
        }

        await WaitForReloadDrainAsync().ConfigureAwait(false);
        await ObserveInitializationAsync().ConfigureAwait(false);

        ProfileGeneration[] generations;
        Task[] retired;
        TaskCompletionSource reloadSignal;
        lock (_gate)
        {
            generations = (_current is { } snapshot
                    ? snapshot.Profiles.Values.Select(static profile => profile.Generation)
                        .Concat(_sessionOverride is AutomaticProfileOverride automatic
                            ? [automatic.Generation]
                            : [])
                    : [])
                .Concat(_automaticOverrides.Values.Select(static registered => registered.Generation))
                .Distinct<ProfileGeneration>(ReferenceEqualityComparer.Instance)
                .ToArray();
            _automaticOverrides.Clear();
            _automaticOverrideOrder.Clear();

            _current = null;
            _sessionOverride = null;
            Volatile.Read(ref _pluginHosts)?.SetPluginEnabledResolver(null);
            retired = _retiredGenerations.ToArray();
            reloadSignal = _reloadCompletionSignal;
        }

        reloadSignal.TrySetResult();

        var currentRetirements = generations.Select(static generation => generation.Retire());
        await Task.WhenAll(retired.Concat(currentRetirements)).ConfigureAwait(false);
    }

    /// <summary>Re-runs plugin MCP discovery and reconnects every server.</summary>
    public Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _pluginHosts)?.RefreshDynamicMcpAsync(cancellationToken) ??
        Task.FromResult(false);

    /// <summary>Status of the plugin-discovered MCP servers (ADR 0033): the plugin data
    /// files are the only MCP configuration form, so server status reads flow through the
    /// active plugin host. Reconnecting servers still appear: their tool list is empty
    /// until the connection returns.</summary>
    public IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers()
    {
        return Volatile.Read(ref _pluginHosts)?.GetDynamicMcpServerInfos() ?? [];
    }

    /// <summary>The live MCP resource servers in id order (ADR 0026 decision 3).
    /// Reconnecting servers still appear: their catalog is empty and reads fail with the
    /// typed unavailable error until the connection returns.</summary>
    public IReadOnlyList<McpResourceServerAccess> GetResourceServers()
    {
        return Volatile.Read(ref _pluginHosts)?.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpResourceServerAccess(
                generation.Id,
                generation.GetResourceCatalog(),
                generation))
            .ToArray() ?? [];
    }

    /// <summary>The live MCP prompt surfaces in id order (ADR 0041): server id, prompt
    /// catalog, and the generation that can expand a prompt. Reconnecting servers
    /// appear with an empty catalog — the tools/resources precedent, no
    /// last-known-good.</summary>
    public IReadOnlyList<McpPromptServerAccess> GetPromptServers()
    {
        return Volatile.Read(ref _pluginHosts)?.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpPromptServerAccess(
                generation.Id,
                generation.GetPromptCatalog(),
                generation))
            .ToArray() ?? [];
    }

    public long Version
    {
        get
        {
            lock (_gate)
            {
                return GetCurrent().Version;
            }
        }
    }

    public MaieuticsRuntimeStatus GetStatus()
    {
        // Launcher probing is filesystem I/O; keep it outside the configuration gate.
        var sandbox = _processSandbox.GetStatus();
        lock (_gate)
        {
            var snapshot = GetCurrent();
            var capabilityInfos = new List<MaieuticsCapabilityInfo>();
            foreach (var profile in snapshot.Profiles.Values
                         .OrderBy(static profile => profile.Id, StringComparer.OrdinalIgnoreCase))
                if (snapshot.Sources.TryGetValue(profile.SourceId, out var source))
                    capabilityInfos.Add(CreateCapabilityInfo(
                        profile.SourceId,
                        profile.Identity.Model,
                        source,
                        snapshot.CapabilityRegistry.Resolve(source, profile.Identity.Model,
                            probe: ReadProbe(source, profile.Identity.Model))));

            if (_sessionOverride is AutomaticProfileOverride automatic &&
                snapshot.Sources.TryGetValue(automatic.SourceId, out var automaticSource))
                capabilityInfos.Add(CreateCapabilityInfo(
                    automatic.SourceId,
                    automatic.Model,
                    automaticSource,
                    snapshot.CapabilityRegistry.Resolve(automaticSource, automatic.Model, automatic.Descriptor,
                        ReadProbe(automaticSource, automatic.Model))));

            return new MaieuticsRuntimeStatus(
                snapshot.Version,
                CreateModelProfileSelectionLocked(snapshot),
                _lastReload ?? new MaieuticsConfigurationReloadInfo(
                    0,
                    MaieuticsConfigurationReloadOutcome.NotAttempted,
                    snapshot.Version),
                capabilityInfos)
            {
                Sandbox = sandbox
            };
        }
    }

    public PromptContributorConfig? ResolvePromptContributor(string contributorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contributorId);
        lock (_gate)
        {
            if (_current is not { } snapshot) return null;
            var contributors = snapshot.Options.Prompts.Contributors;
            if (!contributors.TryGetValue(contributorId, out var configured))
            {
                var key = contributors.Keys.FirstOrDefault(candidate =>
                    string.Equals(candidate, contributorId, StringComparison.OrdinalIgnoreCase));
                if (key is null) return null;
                configured = contributors[key];
            }

            return new PromptContributorConfig
            {
                Enabled = configured.Enabled ?? true,
                Phase = configured.Phase is { } phase && PromptPhases.TryParse(phase, out var parsed)
                    ? parsed
                    : null,
                Priority = configured.Priority,
                MaxCharacters = configured.MaxCharacters,
                Options = configured.RawOptions
            };
        }
    }

    public IReadOnlyList<SubagentProfileOverride> SnapshotSubagentProfileOverrides()
    {
        lock (_gate)
        {
            if (_current is not { } snapshot) return [];
            return
            [
                .. snapshot.Options.Subagents.Profiles
                    .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                    .Select(static pair => new SubagentProfileOverride(
                        pair.Key,
                        pair.Value.Enabled,
                        pair.Value.Description,
                        pair.Value.Instructions,
                        pair.Value.Tools,
                        pair.Value.ExcludeTools,
                        pair.Value.MaxTurnDurationSeconds,
                        pair.Value.MaxDepth))
            ];
        }
    }

    public PluginModelCompleteSettings GetPluginModelCompleteSettings()
    {
        lock (_gate)
        {
            if (_current is not { } snapshot)
                return new PluginModelCompleteSettings(2, 2_048, TimeSpan.FromSeconds(15));
            var options = snapshot.Options.Plugins.ModelComplete;
            return new PluginModelCompleteSettings(
                options.MaxConcurrentPerPlugin,
                options.MaxOutputTokens,
                TimeSpan.FromSeconds(options.TimeoutSeconds));
        }
    }

    public int MaxInputCharacters
    {
        get
        {
            lock (_gate)
            {
                return _current?.Options.Agent.MaxInputCharacters ?? new MaieuticsOptions().Agent.MaxInputCharacters;
            }
        }
    }

    public bool IsCompactionContributorEnabled(string contributorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contributorId);
        lock (_gate)
        {
            if (_current is not { } snapshot) return true;
            foreach (var (id, options) in snapshot.Options.Compaction.Contributors)
                if (string.Equals(id, contributorId, StringComparison.OrdinalIgnoreCase))
                    return options.Enabled ?? true;
            return true;
        }
    }

    public string GetSessionTitleProviderId()
    {
        lock (_gate)
        {
            return _current?.Options.SessionTitle.Provider ?? "builtin:session-title";
        }
    }

    public PromptContributorConfig? Resolve(string contributorId) => ResolvePromptContributor(contributorId);

    private static MaieuticsCapabilityInfo CreateCapabilityInfo(
        string sourceId,
        string model,
        IConfiguredChatClientSource source,
        CapabilityResolution resolution)
    {
        var (capabilities, hostedCapabilities, _) = ResolveSourceCapabilities(source, resolution);
        return new MaieuticsCapabilityInfo(
            sourceId,
            model,
            resolution.Matched,
            resolution.KnownVendor,
            capabilities,
            resolution.Potential,
            hostedCapabilities);
    }

    public async Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeProfileSelection? selection;
        ProfileGenerationLease? generationLease = null;
        try
        {
            lock (_gate)
            {
                var snapshot = GetCurrent();
                selection = SelectRuntimeProfile(snapshot);
                generationLease = selection.Generation.Acquire();
            }

            return await FinishAcquisitionAsync(selection, generationLease, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await RollbackRuntimeProfileAcquisitionAsync(generationLease).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Acquires a run profile lease for one explicit configured profile id or
    /// registered automatic selector, bypassing the process selection. This is the
    /// per-session override path (<c>SessionProfileProvider</c>). Returns <see langword="null" />
    /// when the id no longer resolves — for example after a reload removed the profile — so the
    /// caller falls back to the process selection instead of failing the turn.</summary>
    public async Task<IAgentRunProfileLease?> AcquireProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeProfileSelection? selection;
        ProfileGenerationLease? generationLease = null;
        try
        {
            lock (_gate)
            {
                var snapshot = GetCurrent();
                selection = SelectNamedRuntimeProfile(snapshot, profileId) ??
                            SelectRegisteredAutomaticProfileLocked(snapshot, profileId);
                if (selection is null) return null;
                generationLease = selection.Generation.Acquire();
            }

            return await FinishAcquisitionAsync(selection, generationLease, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await RollbackRuntimeProfileAcquisitionAsync(generationLease).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Completes one acquisition after the selection resolved and its generation
    /// lease was taken: dynamic MCP leases, tool assembly, and the lease wrapper. The
    /// plugin-discovered servers (ADR 0033) are the MCP tool source; a failed dynamic
    /// acquisition rolls the generation lease back with them.</summary>
    private async Task<IAgentRunProfileLease> FinishAcquisitionAsync(
        RuntimeProfileSelection selection,
        ProfileGenerationLease generationLease,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mcpLeases = new List<McpServerGeneration.McpServerLease>();
        try
        {
            if (Volatile.Read(ref _pluginHosts) is { } activePluginHosts)
            {
                var dynamicLeases = await activePluginHosts
                    .AcquireDynamicMcpLeasesAsync(cancellationToken)
                    .ConfigureAwait(false);
                mcpLeases.AddRange(dynamicLeases);
            }
        }
        catch
        {
            await RollbackRuntimeProfileAcquisitionAsync(generationLease, mcpLeases).ConfigureAwait(false);
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var tools = new List<AIFunction>(_builtInTools.Count);
        tools.AddRange(_builtInTools);
        if (selection.HostedCapabilities.Contains(TerminalShellCapability, StringComparer.OrdinalIgnoreCase))
            tools.AddRange(_terminalFunctions.Functions);
        // The IDE family rides live connection state, not a profile capability (ADR 0042
        // decision 9): present when any frontend socket announced ide, absent otherwise —
        // a headless host never offers the family, and per-session liveness is re-checked
        // at invocation.
        if (_ideTools is { Gate.HasIdeFrontend: true } family)
            tools.AddRange(family.Tools);
        var hostedTools = HostedToolCatalog.Create(selection.HostedCapabilities, selection.Settings);
        var hostedSearch = hostedTools.Any(static tool => tool is HostedWebSearchTool);
        var hostedFetch = hostedTools.Any(static tool => tool is HostedWebFetchTool);
        if (!hostedSearch && !hostedFetch) tools.AddRange(_webFetchFunctions.Functions);
        // Global exposed-name uniqueness across the whole MCP union (ADR 0034):
        // adjustment chains can rename tools into collisions that no single server
        // sees, so the union point is the only place the guard can live. The later
        // server (id order) loses the name deterministically instead of failing the
        // turn at the Agent tool registry.
        var exposedToolNames = tools.Select(static function => function.Name).ToHashSet(StringComparer.Ordinal);
        exposedToolNames.Add("set_task_title");
        foreach (var lease in mcpLeases.OrderBy(static lease => lease.ServerId, StringComparer.Ordinal))
        {
            var duplicates = false;
            foreach (var function in lease.Tools)
            {
                if (!exposedToolNames.Add(function.Name))
                {
                    duplicates = true;
                    continue;
                }

                tools.Add(function);
            }

            if (duplicates)
                _logger.LogWarning(
                    "MCP server '{ServerId}' exposed tools whose names duplicate other exposed tools; the duplicates are hidden.",
                    lease.ServerId);
        }

        // Plugin-declared tools (the Tool extension point) join last, through the same
        // global name guard: a worker export may not shadow a built-in, capability-gated,
        // IDE, or MCP tool. Reserved names are also rejected at describe time; this guard
        // covers the names that only exist in the current run's composition.
        if (Volatile.Read(ref _pluginHosts) is { } toolHosts)
        {
            foreach (var function in toolHosts.SnapshotPluginTools())
            {
                if (!exposedToolNames.Add(function.Name))
                {
                    _logger.LogWarning(
                        "Plugin tool '{Tool}' duplicates another exposed tool name; the plugin tool is hidden.",
                        function.Name);
                    continue;
                }

                tools.Add(function);
            }
        }

        var selectedTools = WebToolSelection.Compose(
            tools,
            hostedSearch,
            _webFetchFunctions.Functions,
            hostedFetch);
        return new RuntimeProfileLease(
            generationLease,
            mcpLeases,
            new AgentRunProfile(
                selection.Generation.Client,
                CreateAgentOptions(selection.Snapshot.Options, selection.MaxBuiltinToolCalls,
                    Volatile.Read(ref _toolApproval)),
                selection.Identity,
                selection.Capabilities,
                selection.HostedCapabilities,
                selectedTools,
                hostedTools,
                selection.ContextWindow));
    }

    public MaieuticsModelProfileSelection GetModelProfileSelection()
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            return CreateModelProfileSelectionLocked(snapshot);
        }
    }

    public string ResolveEffectiveProfileId(string? overrideProfileId)
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (overrideProfileId is { } id)
            {
                if (snapshot.Profiles.TryGetValue(id, out var configured)) return configured.Id;
                if (SelectRegisteredAutomaticProfileLocked(snapshot, id) is { } automatic)
                    return automatic.Identity.ProfileId.Value;
            }
            return CreateModelProfileSelectionLocked(snapshot).SelectedProfileId;
        }
    }

    public Task ObserveProfileChanges()
    {
        lock (_gate) return _profileChanged.Task;
    }

    private void NotifyProfileChangeLocked()
    {
        var changed = _profileChanged;
        _profileChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    public IReadOnlyList<MaieuticsModelProfileInfo> GetCachedAutomaticModelProfiles()
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            var selected = _sessionOverride as AutomaticProfileOverride;
            return GetAutomaticProfileCandidates(snapshot, DateTime.UtcNow)
                .Select(candidate => candidate.ToProfileInfo(
                    selected is not null && selected.Matches(candidate)))
                .ToArray();
        }
    }

    public long? GetContextWindow(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId)) return null;
        lock (_gate)
        {
            var snapshot = GetCurrent();
            foreach (var key in snapshot.Profiles.Keys)
                if (string.Equals(key, profileId, StringComparison.OrdinalIgnoreCase))
                    return snapshot.Profiles[key].ContextWindow;

            if (_sessionOverride is AutomaticProfileOverride selected &&
                string.Equals(selected.Selector, profileId, StringComparison.OrdinalIgnoreCase))
                return selected.ContextWindow;
            return _automaticOverrides.GetValueOrDefault(profileId)?.ContextWindow;
        }
    }

    public IReadOnlyList<string> GetModelSourceIds()
    {
        lock (_gate)
        {
            return GetCurrent().Sources.Keys
                .OrderBy(static sourceId => sourceId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    internal IReadOnlyList<RuntimeSourceSummary> GetRuntimeSourceSummaries()
    {
        lock (_gate)
        {
            return GetCurrent().Sources
                .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static pair => new RuntimeSourceSummary(
                    pair.Key,
                    pair.Value.ProviderName,
                    pair.Value.EndpointUri,
                    pair.Value.Vendor,
                    pair.Value is IModelDiscoverySource,
                    pair.Value is IEndpointProbeSource))
                .ToArray();
        }
    }

    public async ValueTask SelectModelProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        if (TrySelectConfiguredProfile(profileId))
        {
            ObserveCompletedRetirements();
            return;
        }

        lock (_gate)
        {
            _ = GetCurrent();
            if (_sessionOverride is AutomaticProfileOverride selected &&
                string.Equals(selected.Selector, profileId, StringComparison.OrdinalIgnoreCase))
                return;
        }

        var candidate = ResolveAutomaticProfile(profileId);
        lock (_gate)
        {
            if (_sessionOverride is AutomaticProfileOverride selected && selected.Matches(candidate)) return;
        }

        ProfileGeneration generation;
        try
        {
            generation = new ProfileGeneration(
                candidate.Source.Create(candidate.Model, ChatClientProfileSettings.Default, candidate.ResolvedCapabilities), _logger);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Could not create automatic model profile {ProfileSelector}.",
                candidate.Selector);
            throw new ArgumentException(
                $"The automatic model profile '{candidate.Selector}' could not be created.",
                nameof(profileId),
                exception);
        }

        var replacement = new AutomaticProfileOverride(candidate, generation);
        var committed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var snapshot = GetCurrent();
                if (!snapshot.Sources.TryGetValue(candidate.SourceId, out var source) ||
                    !string.Equals(source.ProviderName, candidate.Provider, StringComparison.OrdinalIgnoreCase) ||
                    !Equals(source.ClientGenerationKey, candidate.ClientGenerationKey) ||
                    !AutomaticProfileMatches(
                        snapshot,
                        source,
                        candidate.Descriptor,
                        candidate.Capabilities,
                        candidate.HostedCapabilities,
                        candidate.MaxBuiltinToolCalls))
                    throw new ArgumentException(
                        $"The model source '{candidate.SourceId}' changed while the automatic profile was selected. " +
                        "Run model discovery and try again.",
                        nameof(profileId));

                var previous = _sessionOverride as AutomaticProfileOverride;
                _sessionOverride = replacement;
                NotifyProfileChangeLocked();
                committed = true;
                if (previous is not null) TrackRetirementLocked(previous.Generation);
            }
        }
        finally
        {
            if (!committed) await generation.Retire().ConfigureAwait(false);
        }

        ObserveCompletedRetirements();
    }

    public void ResetModelProfile()
    {
        lock (_gate)
        {
            _ = GetCurrent();
            if (_sessionOverride is AutomaticProfileOverride automatic) TrackRetirementLocked(automatic.Generation);

            _sessionOverride = null;
            NotifyProfileChangeLocked();
        }

        ObserveCompletedRetirements();
    }

    public MaieuticsModelProfileInfo? GetRegisteredAutomaticProfile(string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        lock (_gate)
        {
            var snapshot = GetCurrent();
            return _automaticOverrides.TryGetValue(profileId, out var registered) &&
                   AutomaticOverrideValidLocked(snapshot, registered)
                ? registered.ToProfileInfo(false)
                : null;
        }
    }

    public string PrepareProfileOverride(string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (ResolveConfiguredProfileIdLocked(snapshot, profileId) is { } configuredId) return configuredId;
            if (_automaticOverrides.TryGetValue(profileId, out var registered) &&
                AutomaticOverrideValidLocked(snapshot, registered))
                return registered.Selector;
        }

        var candidate = ResolveAutomaticProfile(profileId);
        // A bare model name re-issued against a fresh cache resolves to the canonical
        // selector: reuse the registration before creating a redundant generation.
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (_automaticOverrides.TryGetValue(candidate.Selector, out var registered) &&
                AutomaticOverrideValidLocked(snapshot, registered))
                return registered.Selector;
        }

        ProfileGeneration generation;
        try
        {
            generation = new ProfileGeneration(
                candidate.Source.Create(candidate.Model, ChatClientProfileSettings.Default, candidate.ResolvedCapabilities), _logger);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Could not create automatic model profile {ProfileSelector}.",
                candidate.Selector);
            throw new ArgumentException(
                $"The automatic model profile '{candidate.Selector}' could not be created.",
                nameof(profileId),
                exception);
        }

        var registration = new AutomaticProfileOverride(candidate, generation);
        var committed = false;
        List<string>? evictedSelectors = null;
        try
        {
            lock (_gate)
            {
                var snapshot = GetCurrent();
                if (_automaticOverrides.TryGetValue(candidate.Selector, out var existing))
                {
                    if (AutomaticOverrideValidLocked(snapshot, existing))
                        return existing.Selector;

                    RemoveAutomaticOverrideLocked(existing);
                }

                if (!AutomaticOverrideValidLocked(snapshot, registration))
                    throw new ArgumentException(
                        $"The model source '{candidate.SourceId}' changed while the automatic profile was selected. " +
                        "Run model discovery and try again.",
                        nameof(profileId));

                _automaticOverrides[candidate.Selector] = registration;
                _automaticOverrideOrder.Add(candidate.Selector);
                while (_automaticOverrideOrder.Count > AutomaticOverrideCapacity)
                {
                    var evictedSelector = _automaticOverrideOrder[0];
                    _automaticOverrideOrder.RemoveAt(0);
                    if (_automaticOverrides.Remove(evictedSelector, out var evicted))
                    {
                        TrackRetirementLocked(evicted.Generation);
                        (evictedSelectors ??= []).Add(evictedSelector);
                    }
                }
                NotifyProfileChangeLocked();

                committed = true;
            }
        }
        finally
        {
            // Covers every non-committed exit, including the reuse return and the
            // changed-source throw: the redundant generation retires exactly once.
            if (!committed)
                lock (_gate)
                {
                    TrackRetirementLocked(generation);
                }

            ObserveCompletedRetirements();
        }

        // Eviction logging stays off the gate so a slow sink cannot stall acquisitions.
        if (evictedSelectors is not null)
            foreach (var selector in evictedSelectors)
                _logger.LogWarning(
                    "The registered automatic model profile {ProfileId} was evicted to bound the automatic profile registry.",
                    selector);

        return registration.Selector;
    }

    /// <summary>Resolves one registered automatic selector against the registry. Reload prunes
    /// invalid entries under the same gate, so a present entry is valid and a miss is a plain
    /// unknown id: the caller falls back to the process selection.</summary>
    private RuntimeProfileSelection? SelectRegisteredAutomaticProfileLocked(
        RuntimeSnapshot snapshot,
        string profileId)
    {
        return _automaticOverrides.TryGetValue(profileId, out var automatic)
            ? new RuntimeProfileSelection(
                snapshot,
                automatic.Generation,
                automatic.Identity,
                automatic.Capabilities,
                automatic.HostedCapabilities,
                automatic.MaxBuiltinToolCalls,
                automatic.ContextWindow)
            : null;
    }

    /// <summary>Whether one automatic profile still resolves against the snapshot: its source
    /// must exist with the same provider and client-generation key, and the model must still
    /// resolve to the same capabilities. The same predicate invalidates the process-level
    /// automatic override on reload.</summary>
    private bool AutomaticOverrideValidLocked(RuntimeSnapshot snapshot, AutomaticProfileOverride automatic)
    {
        return snapshot.Sources.TryGetValue(automatic.SourceId, out var source) &&
               string.Equals(source.ProviderName, automatic.Provider, StringComparison.OrdinalIgnoreCase) &&
               Equals(source.ClientGenerationKey, automatic.ClientGenerationKey) &&
               AutomaticProfileMatches(
                   snapshot,
                   source,
                   automatic.Descriptor,
                   automatic.Capabilities,
                   automatic.HostedCapabilities,
                   automatic.MaxBuiltinToolCalls);
    }

    private void RemoveAutomaticOverrideLocked(AutomaticProfileOverride automatic, bool notify = true)
    {
        _automaticOverrides.Remove(automatic.Selector);
        _automaticOverrideOrder.Remove(automatic.Selector);
        TrackRetirementLocked(automatic.Generation);
        if (notify) NotifyProfileChangeLocked();
    }

    public async ValueTask<IReadOnlyList<DiscoveredModelGroup>> GetDiscoveredModelsAsync(
        string? sourceId = null,
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        RuntimeSnapshot initialSnapshot;
        lock (_gate)
        {
            initialSnapshot = GetCurrent();
        }

        if (HasMissingChatGptSubscriptionSource(initialSnapshot, sourceId))
            await RequestReloadAndWaitAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<(string sourceId, string provider, IConfiguredChatClientSource source, long version)> targets;
        lock (_gate)
        {
            var snapshot = GetCurrent();
            targets =
            [
                .. snapshot.Sources
                    .Where(s => sourceId is null ||
                                string.Equals(s.Key, sourceId, StringComparison.OrdinalIgnoreCase))
                    .Select(s => (s.Key, s.Value.ProviderName, s.Value, snapshot.Version))
            ];
        }

        var now = DateTime.UtcNow;
        var results = new List<DiscoveredModelGroup>(targets.Count);
        foreach (var (sid, provider, source, version) in targets)
        {
            if (source is not IModelDiscoverySource discovery) continue;

            var startRevision = GetSourceCredentialRevision(source);
            if (!refresh && _discoveryCache.TryGetValue(sid, out var cached) &&
                now - cached.CachedAt < DiscoveryCacheTtl &&
                cached.ConfigurationVersion == version &&
                Equals(cached.ClientGenerationKey, source.ClientGenerationKey) &&
                string.Equals(cached.CredentialRevision, startRevision, StringComparison.Ordinal))
            {
                results.Add(cached.Result);
                continue;
            }

            try
            {
                var models = await discovery.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
                var group = new DiscoveredModelGroup(sid, provider, null, models);
                var endRevision = GetSourceCredentialRevision(source);
                lock (_gate)
                {
                    if (_current is { } snapshot &&
                        snapshot.Version == version &&
                        snapshot.Sources.TryGetValue(sid, out var currentSource) &&
                        Equals(currentSource.ClientGenerationKey, source.ClientGenerationKey) &&
                        string.Equals(startRevision, endRevision, StringComparison.Ordinal) &&
                        string.Equals(endRevision, GetSourceCredentialRevision(currentSource), StringComparison.Ordinal))
                    {
                        _discoveryCache[sid] = new CachedDiscovery(
                            group,
                            now,
                            version,
                            source.ClientGenerationKey,
                            endRevision);
                    }
                }

                results.Add(group);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Model discovery failed for source '{SourceId}' using provider '{Provider}'.",
                    sid,
                    provider);
                results.Add(new DiscoveredModelGroup(sid, provider, ModelDiscoveryFailureKind.ProviderError, []));
            }
        }

        return results;
    }

    public async ValueTask<EndpointProbeEntry> ProbeEndpointAsync(
        string sourceId,
        string? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        cancellationToken.ThrowIfCancellationRequested();
        IConfiguredChatClientSource source;
        string configuredModel;
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (!snapshot.Sources.TryGetValue(sourceId, out var resolvedSource))
                throw new ArgumentException($"The model source '{sourceId}' is not configured.", nameof(sourceId));
            source = resolvedSource;
            if (source is not IEndpointProbeSource)
                throw new ArgumentException(
                    $"The model source '{sourceId}' does not support endpoint probing.",
                    nameof(sourceId));
            configuredModel = model ?? snapshot.Profiles.Values
                .FirstOrDefault(profile =>
                    string.Equals(profile.SourceId, sourceId, StringComparison.OrdinalIgnoreCase))?.Identity.Model ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(model) && configuredModel.Length == 0)
        {
            var discovered = await GetDiscoveredModelsAsync(sourceId, refresh: false, cancellationToken)
                .ConfigureAwait(false);
            configuredModel = discovered.FirstOrDefault(group => group.Failure is null)?.Models.FirstOrDefault()?.Id
                              ?? string.Empty;
        }

        var resolvedModel = string.IsNullOrWhiteSpace(model) ? configuredModel : model;
        if (string.IsNullOrWhiteSpace(resolvedModel))
            throw new ArgumentException(
                $"The model source '{sourceId}' has no configured or discovered model to probe.",
                nameof(model));
        if (resolvedModel.Length > 256)
            throw new ArgumentException(
                "The model identifier is too long to probe.",
                nameof(model));

        var probeSource = (IEndpointProbeSource)source;
        var report = await probeSource.ProbeAsync(resolvedModel, cancellationToken).ConfigureAwait(false);
        if (_endpointProbes is null)
            return new EndpointProbeEntry(
                probeSource.ProbeEndpointUri.AbsoluteUri,
                resolvedModel,
                DateTimeOffset.UtcNow,
                report.Capabilities,
                [],
                report.Detail);
        return _endpointProbes.Save(probeSource.ProbeEndpointUri.AbsoluteUri, resolvedModel, report);
    }

    public IReadOnlyList<EndpointProbeEntry> GetEndpointProbes()
    {
        return _endpointProbes?.Snapshot() ?? [];
    }

    public void ClearEndpointProbes()
    {
        _endpointProbes?.Clear();
    }

    internal Task InitializeAsync(PluginHostManager activePluginHosts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activePluginHosts);
        lock (_initializationGate)
        {
            if (_pluginHosts is { } existing && !ReferenceEquals(existing, activePluginHosts))
                throw new InvalidOperationException(
                    "The runtime configuration is already bound to a different plugin host manager.");

            Volatile.Write(ref _pluginHosts, activePluginHosts);
            activePluginHosts.SettingsResolver = ResolvePluginSettings;
            if (_processSandbox is Processes.PolicyProcessSandboxPolicy sandbox)
                sandbox.SetProfileSource(activePluginHosts.SnapshotSandboxProfiles);
            activePluginHosts.SetReservedToolNames(ReservedToolNames);
            activePluginHosts.SetPluginEnabledResolver(id =>
                (ResolvePromptContributor(id)?.Enabled ?? true) && IsCompactionContributorEnabled(id));
            activePluginHosts.ModelProvidersChanged = SignalReload;
            return _initialization ??= InitializeCoreAsync(cancellationToken);
        }
    }

    private bool TrySelectConfiguredProfile(string value)
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (ResolveConfiguredProfileIdLocked(snapshot, value) is not { } profileId) return false;
            SetConfiguredProfileOverrideLocked(profileId);
            return true;
        }
    }

    /// <summary>Resolves one selection value against the configured profiles: an exact
    /// profile id, or a model name that matches exactly one configured profile.</summary>
    private string? ResolveConfiguredProfileIdLocked(RuntimeSnapshot snapshot, string value)
    {
        if (snapshot.Profiles.TryGetValue(value, out var exact)) return exact.Id;

        var modelMatches = snapshot.Profiles.Values
            .Where(profileEntry => string.Equals(
                profileEntry.Identity.Model,
                value,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(static profileEntry => profileEntry.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        switch (modelMatches.Length)
        {
            case 0:
                return null;
            case 1:
                return modelMatches[0].Id;
            default:
                throw new ArgumentException(
                    $"The model '{value}' matches multiple configured model profiles: " +
                    $"{string.Join(", ", modelMatches.Select(static match => $"'{match.Id}'"))}. " +
                    "Use a profile ID.",
                    nameof(value));
        }
    }

    private AutomaticProfileCandidate ResolveAutomaticProfile(string value)
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            var candidates = GetAutomaticProfileCandidates(snapshot, DateTime.UtcNow);
            AutomaticProfileCandidate[] matches;
            if (value.StartsWith('@'))
            {
                if (!MaieuticsAutomaticProfileSelector.TryParse(value, out var sourceId, out var model))
                    throw new ArgumentException(
                        "Automatic model profile selectors must use the form '@source/model'.",
                        nameof(value));

                matches = candidates
                    .Where(candidate =>
                        string.Equals(candidate.SourceId, sourceId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(candidate.Model, model, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            else
            {
                matches = candidates
                    .Where(candidate => string.Equals(
                        candidate.Model,
                        value,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            return matches.Length switch
            {
                1 => matches[0],
                > 1 => throw new ArgumentException(
                    $"The discovered model '{value}' is available from multiple sources: " +
                    $"{string.Join(", ", matches.Select(static match => $"'{match.Selector}'"))}. " +
                    "Use a qualified automatic profile selector.",
                    nameof(value)),
                _ => throw new ArgumentException(
                    $"The model profile or discovered model '{value}' is not available in the discovery cache. " +
                    "Run '%model available' first.",
                    nameof(value))
            };
        }
    }

    internal async Task WarmUncachedModelDiscoveryAsync(
        TimeSpan perSourceTimeout,
        CancellationToken cancellationToken)
    {
        List<string> uncachedSourceIds;
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var snapshot = GetCurrent();
            uncachedSourceIds = [];
            foreach (var (sourceId, source) in snapshot.Sources)
            {
                if (source is not IModelDiscoverySource) continue;
                if (_discoveryCache.TryGetValue(sourceId, out var cached) &&
                    now - cached.CachedAt < DiscoveryCacheTtl &&
                    cached.Result.Failure is null &&
                    Equals(cached.ClientGenerationKey, source.ClientGenerationKey) &&
                    string.Equals(cached.CredentialRevision, GetSourceCredentialRevision(source), StringComparison.Ordinal))
                {
                    continue;
                }

                if (source is IChatGptModelSource chatGpt &&
                    _chatGptAuth?.GetCachedModels(chatGpt.Account).Count > 0)
                {
                    continue;
                }

                uncachedSourceIds.Add(sourceId);
            }
        }

        if (uncachedSourceIds.Count == 0) return;

        var tasks = uncachedSourceIds.Select(async sourceId =>
        {
            using var timeout = new CancellationTokenSource(perSourceTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await GetDiscoveredModelsAsync(sourceId, refresh: false, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Model discovery warm-up timed out for source '{SourceId}'.", sourceId);
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private IReadOnlyList<AutomaticProfileCandidate> GetAutomaticProfileCandidates(
        RuntimeSnapshot snapshot,
        DateTime now)
    {
        var candidates = new Dictionary<string, AutomaticProfileCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var cached in _discoveryCache.Values)
        {
            if (now - cached.CachedAt >= DiscoveryCacheTtl ||
                cached.Result.Failure is not null ||
                !snapshot.Sources.TryGetValue(cached.Result.SourceId, out var source) ||
                !Equals(cached.ClientGenerationKey, source.ClientGenerationKey) ||
                !string.Equals(cached.CredentialRevision, GetSourceCredentialRevision(source), StringComparison.Ordinal))
                continue;

            foreach (var model in cached.Result.Models)
            {
                if (string.IsNullOrWhiteSpace(model.Id)) continue;

                var selector = MaieuticsAutomaticProfileSelector.Format(cached.Result.SourceId, model.Id);
                var resolution = snapshot.CapabilityRegistry.Resolve(source, model.Id, model, ReadProbe(source, model.Id));
                var (capabilities, hostedCapabilities, maxBuiltinToolCalls) =
                    ResolveSourceCapabilities(source, resolution);
                candidates.TryAdd(selector, new AutomaticProfileCandidate(
                    selector,
                    cached.Result.SourceId,
                    source.ProviderName,
                    model.Id,
                    source.ClientGenerationKey,
                    capabilities,
                    hostedCapabilities,
                    maxBuiltinToolCalls,
                    resolution.Effective,
                    source,
                    model));
            }
        }

        if (_chatGptAuth is not null)
        {
            foreach (var (sourceId, source) in snapshot.Sources)
            {
                if (source is not IChatGptModelSource chatGpt) continue;
                foreach (var persisted in _chatGptAuth.GetCachedModels(chatGpt.Account))
                {
                    if (string.IsNullOrWhiteSpace(persisted.Id)) continue;
                    var selector = MaieuticsAutomaticProfileSelector.Format(sourceId, persisted.Id);
                    if (candidates.ContainsKey(selector)) continue;

                    var descriptor = new AgentModelDescriptor(
                        persisted.Id,
                        ChatGptProtocol.ProviderName,
                        "ChatGPT Subscription",
                        createdAt: null,
                        contextWindow: persisted.ContextWindow,
                        family: persisted.Family,
                        maxOutputTokens: persisted.MaxOutputTokens);
                    var resolution = snapshot.CapabilityRegistry.Resolve(
                        source, persisted.Id, descriptor, ReadProbe(source, persisted.Id));
                    var (capabilities, hostedCapabilities, maxBuiltinToolCalls) =
                        ResolveSourceCapabilities(source, resolution);
                    candidates.TryAdd(selector, new AutomaticProfileCandidate(
                        selector,
                        sourceId,
                        source.ProviderName,
                        persisted.Id,
                        source.ClientGenerationKey,
                        capabilities,
                        hostedCapabilities,
                        maxBuiltinToolCalls,
                        resolution.Effective,
                        source,
                        descriptor));
                }
            }
        }

        return candidates.Values
            .OrderBy(static candidate => candidate.Selector, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void SetConfiguredProfileOverrideLocked(string profileId)
    {
        if (_sessionOverride is AutomaticProfileOverride automatic) TrackRetirementLocked(automatic.Generation);

        _sessionOverride = new ConfiguredProfileOverride(profileId);
        NotifyProfileChangeLocked();
    }

    private void TrackRetirementLocked(ProfileGeneration generation)
    {
        _retiredGenerations.Add(generation.Retire());
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var candidate = CreateCandidate();
        var snapshot = await BuildSnapshotAsync(candidate, null, 1, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _current = snapshot;
                snapshot = null;
            }

            Volatile.Read(ref _pluginHosts)?.RefreshPluginEnablement();
            StartReloadLoop();
        }
        finally
        {
            if (snapshot is not null) await RetireSnapshotAsync(snapshot).ConfigureAwait(false);
        }
    }

    private async Task ObserveInitializationAsync()
    {
        Task? task;
        lock (_initializationGate)
        {
            task = _initialization;
        }

        if (task is null) return;

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Host startup observes readiness failures. Disposal only needs to observe terminal completion.
        }
    }

    private static Task RetireSnapshotAsync(RuntimeSnapshot snapshot)
    {
        var modelRetirements = snapshot.Profiles.Values
            .Select(static profile => profile.Generation)
            .Distinct<ProfileGeneration>(ReferenceEqualityComparer.Instance)
            .Select(static generation => generation.Retire());
        return Task.WhenAll(modelRetirements);
    }

    private void StartReloadLoop()
    {
        lock (_initializationGate)
        {
            if (_reloadSubscription is not null) return;

            _fileErrorSubscription = _fileErrors.RegisterSignal(SignalReload);
            _chatGptAuthSubscription = _chatGptAuth?.RegisterAccountsChanged(OnChatGptAuthChanged);
            _reloadSubscription = ChangeToken.OnChange(_configuration.GetReloadToken, SignalReload);
            _reloadLoop = Task.Run(ProcessReloadsAsync);
            SignalReload();
        }
    }

    private void SignalReload()
    {
        lock (_gate)
        {
            if (_disposed != 0) return;

            Interlocked.Increment(ref _reloadRequest);
            _reloadSignals.Writer.TryWrite(0);
        }
    }

    private async Task ProcessReloadsAsync()
    {
        await foreach (var _ in _reloadSignals.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            while (true)
            {
                long request;
                lock (_gate)
                {
                    request = _reloadRequest;
                    if (_completedReloadRequest >= request) break;
                }

                var attempt = Interlocked.Increment(ref _reloadAttempt);
                var loadError = _fileErrors.TakeLatest();
                var outcome = MaieuticsConfigurationReloadOutcome.Rejected;
                try
                {
                    outcome = await ReloadAsync().ConfigureAwait(false)
                        ? MaieuticsConfigurationReloadOutcome.Applied
                        : MaieuticsConfigurationReloadOutcome.Unchanged;
                }
                catch (Exception exception)
                {
                    _logger.LogError(loadError ?? exception,
                        "Rejected an invalid Maieutics configuration update. Version {ConfigurationVersion} remains active.",
                        Version);
                }

                ObserveCompletedRetirements();

                TaskCompletionSource completed;
                lock (_gate)
                {
                    if (_current is { } snapshot)
                        _lastReload = new MaieuticsConfigurationReloadInfo(attempt, outcome, snapshot.Version);

                    Interlocked.Exchange(ref _completedReloadAttempt, attempt);
                    _completedReloadRequest = request;
                    completed = _reloadCompletionSignal;
                    _reloadCompletionSignal =
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                completed.TrySetResult();
            }
        }
    }

    /// <summary>
    ///     Waits until the configuration reload loop has finished applying a request newer than
    ///     <paramref name="afterRequest"/>. The wait is signal-driven: each completed reload swaps a
    ///     fresh completion source, so waiters never busy-spin or rely on polling a counter.
    /// </summary>
    internal Task WaitForReloadCompletionAsync(long afterRequest, CancellationToken cancellationToken)
    {
        return WaitForReloadCompletionCoreAsync(afterRequest, cancellationToken);
    }

    /// <summary>Triggers an immediate reload of the underlying configuration providers and waits
    /// until the reload loop finishes evaluating the resulting request.</summary>
    internal async Task<MaieuticsConfigurationReloadInfo> ReloadNowAsync(CancellationToken cancellationToken)
    {
        if (_configuration is IConfigurationRoot root) root.Reload();

        long targetRequest;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return _lastReload ?? new MaieuticsConfigurationReloadInfo(
                    0,
                    MaieuticsConfigurationReloadOutcome.NotAttempted,
                    _current?.Version ?? 0);
            }

            targetRequest = Interlocked.Increment(ref _reloadRequest);
            _reloadSignals.Writer.TryWrite(0);
        }

        await WaitForReloadCompletionCoreAsync(targetRequest - 1, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return _lastReload ?? new MaieuticsConfigurationReloadInfo(
                0,
                MaieuticsConfigurationReloadOutcome.NotAttempted,
                _current?.Version ?? 0);
        }
    }

    private async Task RequestReloadAndWaitAsync(CancellationToken cancellationToken)
    {
        long targetRequest;
        lock (_gate)
        {
            if (_disposed != 0) return;

            targetRequest = Interlocked.Increment(ref _reloadRequest);
            _reloadSignals.Writer.TryWrite(0);
        }

        await WaitForReloadCompletionCoreAsync(targetRequest - 1, cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForReloadCompletionCoreAsync(long afterRequest, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource signal;
            lock (_gate)
            {
                if (_completedReloadRequest > afterRequest) return;
                ObjectDisposedException.ThrowIf(_disposed != 0, this);

                signal = _reloadCompletionSignal;
            }

            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Waits until the active configuration snapshot's version reaches at least
    ///     <paramref name="version"/> — the observable "reload applied" transition. A reload
    ///     commits the replacement snapshot under the gate before the reload loop completes its
    ///     signal, so an awaited task guarantees the configuration that version represents is
    ///     active and a subsequent <see cref="Version"/> (or status) read cannot observe an
    ///     older snapshot. The wait wakes on every completed reload attempt (applied, unchanged,
    ///     or rejected) and re-checks the version, so a rejected or no-op reload keeps the
    ///     waiter waiting instead of falsely satisfying it.
    /// </summary>
    internal Task WaitForVersionAsync(long version, CancellationToken cancellationToken)
    {
        return WaitForVersionCoreAsync(version, cancellationToken);
    }

    private async Task WaitForVersionCoreAsync(long version, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource signal;
            lock (_gate)
            {
                if (_current is { } snapshot && snapshot.Version >= version) return;

                signal = _reloadCompletionSignal;
            }

            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WaitForReloadDrainAsync()
    {
        if (_reloadLoop.IsCompleted) return;
        try
        {
            await _reloadLoop.WaitAsync(ReloadDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "The configuration reload loop did not drain within {TimeoutSeconds}s; disposal continues " +
                "with the remaining runtime state.",
                ReloadDrainTimeout.TotalSeconds);
        }
    }

    private async Task<bool> ReloadAsync()
    {
        if (_configurationFile is { Required: true, Path: { } requiredPath } &&
            !File.Exists(requiredPath))
            throw new FileNotFoundException("The selected Maieutics configuration file no longer exists.",
                requiredPath);

        ValidateConfigurationFileSyntax();
        var candidate = CreateCandidate();

        RuntimeSnapshot previous;
        List<string>? removedRegistered = null;
        lock (_gate)
        {
            previous = GetCurrent();
            if (HasSameConfiguration(previous, candidate)) return false;
        }

        var sandbox = _processSandbox as Processes.PolicyProcessSandboxPolicy;
        var launchSettings = sandbox?.Prepare(candidate.Options.ProcessSandbox);
        var replacement = await BuildSnapshotAsync(
            candidate,
            previous,
            checked(previous.Version + 1),
            CancellationToken.None).ConfigureAwait(false);
        string? removedOverride = null;
        var committed = false;
        try
        {
            lock (_gate)
            {
                // The drain in DisposeAsync is only a bounded wait: a reload whose snapshot
                // build outran it (MCP stdio initialization can take tens of seconds) must not
                // commit a fresh snapshot into a disposed runtime — that would resurrect
                // GetCurrent, hand out leases from retired generations, and strand the
                // replacement's own generations outside every retirement list. Throwing here
                // routes the replacement into the catch's retirement below.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                previous = GetCurrent();
                _current = replacement;
                if (sandbox is not null && launchSettings is not null) sandbox.Publish(launchSettings);
                committed = true;
                Volatile.Write(ref _toolApproval, CreateApprovalOptions());
                _toolApprovalWaitTimeout?.Update(Frontend.ToolApprovalWaitTimeout.Read(_configuration));
                switch (_sessionOverride)
                {
                    case ConfiguredProfileOverride configured
                        when !replacement.Profiles.ContainsKey(configured.ProfileId):
                        removedOverride = configured.ProfileId;
                        _sessionOverride = null;
                        break;
                    case AutomaticProfileOverride automatic
                        when !AutomaticOverrideValidLocked(replacement, automatic):
                        removedOverride = automatic.Selector;
                        _sessionOverride = null;
                        TrackRetirementLocked(automatic.Generation);
                        break;
                }

                // Registered automatic profiles (session overrides) follow the same
                // invalidation rule as the process-level automatic override: an entry whose
                // source or resolved capabilities changed stops resolving, and its session
                // falls back to the process selection on the next acquisition.
                foreach (var selector in _automaticOverrideOrder.ToArray())
                {
                    if (!_automaticOverrides.TryGetValue(selector, out var registered) ||
                        AutomaticOverrideValidLocked(replacement, registered)) continue;
                    RemoveAutomaticOverrideLocked(registered, notify: false);
                    removedRegistered ??= [];
                    removedRegistered.Add(selector);
                }

                NotifyProfileChangeLocked();

                var retained = replacement.Profiles.Values
                    .Select(static profile => profile.Generation)
                    .ToHashSet<ProfileGeneration>(ReferenceEqualityComparer.Instance);
                var retired = previous.Profiles.Values
                    .Select(static profile => profile.Generation)
                    .Distinct<ProfileGeneration>(ReferenceEqualityComparer.Instance)
                    .Where(generation => !retained.Contains(generation))
                    .ToList();
                _retiredGenerations.AddRange(retired.Select(static generation => generation.Retire()));
            }
        }
        catch
        {
            // The runtime was disposed while this reload was in flight and the replacement never
            // became the active snapshot, so its freshly built generations would otherwise leak.
            // When the replacement was already committed, disposal owns its retirement instead.
            if (!committed) await RetireSnapshotAsync(replacement).ConfigureAwait(false);

            throw;
        }

        if (committed)
            Volatile.Read(ref _pluginHosts)?.NotifyConfigurationChanged();

        if (removedOverride is not null)
            _logger.LogWarning(
                "The selected model profile {ProfileId} is no longer available; subsequent runs will use default profile {DefaultProfileId}.",
                removedOverride,
                replacement.DefaultProfileId);

        foreach (var selector in removedRegistered ?? [])
            _logger.LogWarning(
                "The registered automatic model profile {ProfileId} is no longer available; sessions overriding to it fall back to the process selection.",
                selector);

        _logger.LogInformation("Applied Maieutics configuration version {ConfigurationVersion}.", replacement.Version);
        return true;
    }

    private async Task<RuntimeSnapshot> BuildSnapshotAsync(
        Candidate candidate,
        RuntimeSnapshot? previous,
        long version,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var createdProfiles = new List<ProfileGeneration>();
        try
        {
            var entries = new Dictionary<string, ProfileEntry>(StringComparer.OrdinalIgnoreCase);
            var sourceMap = new Dictionary<string, IConfiguredChatClientSource>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in candidate.Sources) sourceMap.Add(source.Id, source.Source);

            foreach (var profile in candidate.Profiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resolution = candidate.CapabilityRegistry.Resolve(profile.Source, profile.Model,
                    probe: ReadProbe(profile.Source, profile.Model));
                var (capabilities, hostedCapabilities, maxBuiltinToolCalls) =
                    ResolveSourceCapabilities(profile.Source, resolution);
                ProfileGeneration generation;
                if (previous is not null &&
                    previous.Profiles.TryGetValue(profile.Id, out var previousProfile) &&
                    previousProfile.Key == profile.Key &&
                    previousProfile.Capabilities == capabilities &&
                    HostedCapabilitiesEqual(previousProfile.HostedCapabilities, hostedCapabilities) &&
                    previousProfile.MaxBuiltinToolCalls == maxBuiltinToolCalls)
                {
                    generation = previousProfile.Generation;
                }
                else
                {
                    generation = new ProfileGeneration(
                        profile.Source.Create(profile.Model, profile.Settings, resolution.Effective), _logger);
                    createdProfiles.Add(generation);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var identity = new AgentModelIdentity(
                    new AgentModelProfileId(profile.Id),
                    profile.Source.ProviderName,
                    profile.Model);
                entries.Add(profile.Id, new ProfileEntry(
                    profile.Id,
                    profile.SourceId,
                    profile.Key,
                    identity,
                    capabilities,
                    hostedCapabilities,
                    maxBuiltinToolCalls,
                    profile.ContextWindow,
                    generation));
            }

            cancellationToken.ThrowIfCancellationRequested();

            return new RuntimeSnapshot(
                version,
                candidate.Options,
                candidate.DefaultProfileId,
                entries,
                sourceMap,
                candidate.CapabilityRegistry,
                candidate.AppPermissionsDefaults,
                candidate.WorkspacePermissionsProfile,
                candidate.Key);
        }
        catch
        {
            var retirements = createdProfiles
                .Select(static generation => generation.Retire());
            await Task.WhenAll(retirements).ConfigureAwait(false);
            throw;
        }
    }

    private Candidate CreateCandidate()
    {
        var root = _configuration.GetSection(MaieuticsOptions.SectionName);
        var options = new MaieuticsOptions();
        root.Bind(options);
        var rawPluginSettings = LoadRawPluginSettings();
        options.Plugins.Settings = rawPluginSettings;
        options.Plugins.ConfigurationOverrides = LoadPluginSettingOverrides(rawPluginSettings);
        BindPromptContributorOptions(root.GetSection("Prompts:Contributors"), options.Prompts.Contributors);
        LoadRawPromptContributorOptions(options.Prompts.Contributors);
        BindCompactionContributorOptions(
            root.GetSection("Compaction:Contributors"), options.Compaction.Contributors);
        BindExplicitEmptySubagentToolArrays(root, options);
        // The two configuration-owned layers of the overlay (AGENTS.md invariant 20): the
        // app-wide defaults bound from Maieutics:Permissions and the workspace permissions.json
        // profile beside the active maieutics.json. Both are read here so the candidate carries
        // them into the snapshot the layer source serves; an invalid profile throws the loader's
        // typed failure, which rejects the reload and keeps the last-known-good snapshot.
        var appPermissionsDefaults = CreatePermissionsDefaultsLayer(options.Permissions);
        var workspacePermissionsProfile = LoadWorkspacePermissionsProfile();
        NormalizeAgentHistoryLimit(root, options);
        options.ValidateCommon();
        var capabilityRegistry = CapabilityRegistry.Create(root);

        var hasNewSchema = !string.IsNullOrWhiteSpace(root["DefaultProfile"]) ||
                           root.GetSection("Profiles").GetChildren().Any() ||
                           root.GetSection("Sources").GetChildren()
                               .Any(static source => !string.IsNullOrWhiteSpace(source["Provider"]));
        var hasLegacySchema = root.GetSection("Model").GetChildren().Any() ||
                              root.GetSection("Providers").GetChildren().Any();
        if (hasNewSchema && hasLegacySchema)
            throw new InvalidOperationException(
                "The named Sources/Profiles configuration cannot be combined with legacy Model configuration.");

        if (!hasNewSchema && !hasLegacySchema)
        {
            var syntheticSources = new Dictionary<string, BoundSource>(StringComparer.OrdinalIgnoreCase);
            var syntheticProfiles = new List<CandidateProfile>();
            var syntheticDefault = string.Empty;
            AddPluginModelProviderSources(syntheticSources);
            AddChatGptSubscriptionSources(syntheticSources, syntheticProfiles, ref syntheticDefault, allowDefaultProfile: true);
            return CreateCandidate(
                options,
                syntheticDefault,
                syntheticProfiles,
                syntheticSources.Values.ToArray(),
                capabilityRegistry,
                appPermissionsDefaults,
                workspacePermissionsProfile);
        }

        return hasNewSchema
            ? CreateNamedCandidate(root, options, capabilityRegistry, appPermissionsDefaults, workspacePermissionsProfile)
            : CreateLegacyCandidate(root, options, capabilityRegistry, appPermissionsDefaults, workspacePermissionsProfile);
    }

    private Candidate CreateNamedCandidate(
        IConfigurationSection root,
        MaieuticsOptions options,
        CapabilityRegistry capabilityRegistry,
        PermissionLayer? appPermissionsDefaults,
        PermissionLayer? workspacePermissionsProfile)
    {
        var sources = new Dictionary<string, BoundSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceSection in root.GetSection("Sources").GetChildren())
        {
            var sourceId = ValidateIdentifier(sourceSection.Key, "source");
            if (sources.ContainsKey(sourceId))
                throw new InvalidOperationException($"A model source named '{sourceId}' is configured more than once.");
            var provider = sourceSection["Provider"];
            ArgumentException.ThrowIfNullOrWhiteSpace(provider);
            if (!_factories.TryGetValue(provider, out var factory))
                throw new NotSupportedException($"The model provider '{provider}' is not registered.");

            var source = factory.BindSource(sourceId, sourceSection);
            ValidateBoundSource(factory, source);
            sources.Add(sourceId, new BoundSource(sourceId, source));
        }

        AddPluginModelProviderSources(sources);
        var syntheticProfiles = new List<CandidateProfile>();
        var unusedDefault = string.Empty;
        AddChatGptSubscriptionSources(sources, syntheticProfiles, ref unusedDefault, allowDefaultProfile: false);
        if (sources.Count == 0) throw new InvalidOperationException("At least one model source must be configured.");

        var profiles = new List<CandidateProfile>();
        var profileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profileSection in root.GetSection("Profiles").GetChildren())
        {
            var profileId = ValidateIdentifier(profileSection.Key, "profile");
            if (!profileIds.Add(profileId))
                throw new InvalidOperationException(
                    $"A model profile named '{profileId}' is configured more than once.");

            ValidateKeys(profileSection, "Source", "Model", "MaxOutputTokens", "ReasoningEffort",
                "ContextWindow", "EnableWebFetch", "EnableCodeInterpreter", "FileSearchVectorStoreId");
            var contextWindow = ParseContextWindow(profileSection["ContextWindow"]);
            var sourceId = ValidateIdentifier(profileSection["Source"], "source");
            var model = profileSection["Model"];
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            if (!sources.TryGetValue(sourceId, out var source))
                throw new InvalidOperationException(
                    $"Model profile '{profileId}' references unknown source '{sourceId}'.");

            var settings = new ChatClientProfileSettings(
                BindNullableInt(profileSection, "MaxOutputTokens"),
                profileSection["ReasoningEffort"],
                profileSection.GetValue<bool>("EnableWebFetch") &&
                source.Source.FormatCapabilities.Contains("WebFetch", StringComparer.Ordinal),
                profileSection.GetValue<bool>("EnableCodeInterpreter") &&
                source.Source.FormatCapabilities.Contains("CodeInterpreter", StringComparer.Ordinal),
                source.Source.FormatCapabilities.Contains("FileSearch", StringComparer.Ordinal)
                    ? profileSection["FileSearchVectorStoreId"]
                    : null);
            settings.Validate();

            profiles.Add(new CandidateProfile(
                profileId,
                source.Id,
                model,
                source.Source,
                settings,
                new ProfileKey(
                    NormalizeIdentifier(profileId),
                    NormalizeIdentifier(source.Id),
                    source.Source.ProviderName,
                    source.Source.ClientGenerationKey,
                    model,
                    settings),
                contextWindow));
        }

        if (profiles.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(options.DefaultProfile))
                throw new InvalidOperationException(
                    $"Default model profile '{options.DefaultProfile}' does not exist.");

            var zeroConfigDefault = syntheticProfiles.Count > 0 ? syntheticProfiles[0].Id : string.Empty;
            return CreateCandidate(
                options,
                zeroConfigDefault,
                syntheticProfiles,
                sources.Values.ToArray(),
                capabilityRegistry,
                appPermissionsDefaults,
                workspacePermissionsProfile);
        }

        foreach (var synthetic in syntheticProfiles)
        {
            if (profileIds.Add(synthetic.Id))
                profiles.Add(synthetic);
        }

        var defaultProfileId = ValidateIdentifier(options.DefaultProfile, "profile");
        var defaultProfile = profiles.FirstOrDefault(profile =>
            string.Equals(profile.Id, defaultProfileId, StringComparison.OrdinalIgnoreCase));
        if (defaultProfile is null)
            throw new InvalidOperationException($"Default model profile '{defaultProfileId}' does not exist.");
        return CreateCandidate(
            options,
            defaultProfile.Id,
            profiles,
            sources.Values.ToArray(),
            capabilityRegistry,
            appPermissionsDefaults,
            workspacePermissionsProfile);
    }

    private Candidate CreateLegacyCandidate(
        IConfigurationSection root,
        MaieuticsOptions options,
        CapabilityRegistry capabilityRegistry,
        PermissionLayer? appPermissionsDefaults,
        PermissionLayer? workspacePermissionsProfile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Model.Name);
        var provider = string.IsNullOrWhiteSpace(options.Model.Provider) ? "OpenAI" : options.Model.Provider;
        if (!_factories.TryGetValue(provider, out var factory))
            throw new NotSupportedException($"The model provider '{provider}' is not registered.");

        var sourceId = ValidateIdentifier(provider.ToLowerInvariant(), "source");
        var profileId = "default";
        var sourceSection = MergeLegacySourceSections(
            root.GetSection($"Providers:{provider}"),
            root.GetSection($"Sources:{sourceId}"));
        var source = factory.BindSource(sourceId, sourceSection);
        ValidateBoundSource(factory, source);
        var profile = new CandidateProfile(
            profileId,
            sourceId,
            options.Model.Name,
            source,
            ChatClientProfileSettings.Default,
            new ProfileKey(
                NormalizeIdentifier(profileId),
                NormalizeIdentifier(sourceId),
                source.ProviderName,
                source.ClientGenerationKey,
                options.Model.Name,
                ChatClientProfileSettings.Default),
            ContextWindow: null);
        var sources = new List<BoundSource> { new(sourceId, source) };
        AddPluginModelProviderSources(sources);
        AddChatGptSubscriptionSources(sources);
        return CreateCandidate(
            options,
            profileId,
            [profile],
            sources,
            capabilityRegistry,
            appPermissionsDefaults,
            workspacePermissionsProfile);
    }

    /// <summary>Adds one source per plugin-declared model provider that no configured source
    /// already selects. The synthetic source has no profile; its models are reachable through
    /// discovery and automatic selectors, while a configured source can name a profile
    /// explicitly. A plugin provider set change therefore changes the source catalog and the
    /// configuration snapshot version.</summary>
    private void AddPluginModelProviderSources(Dictionary<string, BoundSource> sources)
    {
        if (Volatile.Read(ref _pluginHosts) is not { } hosts) return;
        var catalog = hosts.SnapshotModelProviders();
        var logger = _logger;
        foreach (var diagnostic in catalog.Diagnostics)
            logger.LogWarning("Plugin model provider declaration: {Diagnostic}", diagnostic);

        var configured = sources.Values
            .Select(static bound => bound.Source)
            .OfType<IPluginModelProviderSource>()
            .Select(static provider => (provider.PluginId, provider.ProviderId))
            .ToHashSet();
        foreach (var provider in catalog.Providers)
        {
            if (configured.Contains((provider.PluginId, provider.Id))) continue;
            // A scriptable provider without an approved network grant could never stream;
            // keeping it out of the source catalog avoids offering an unusable profile.
            if (provider.RequiresWorker && !hosts.PluginHasNetworkAccess(provider.PluginId))
            {
                _logger.LogWarning(
                    "Plugin model provider '{PluginId}/{ProviderId}' is hidden until the plugin holds an approved network grant.",
                    provider.PluginId,
                    provider.Id);
                continue;
            }

            var sourceId = provider.SyntheticSourceId;
            if (sources.ContainsKey(sourceId)) continue;
            var source = PluginModelProviderFactory.CreateSynthetic(
                provider,
                hosts,
                _endpointProbes,
                logger is null ? null : message => logger.LogWarning("{ProviderDiagnostic}", message));
            sources.Add(sourceId, new BoundSource(sourceId, source));
        }
    }

    private void AddPluginModelProviderSources(List<BoundSource> sources)
    {
        var map = sources.ToDictionary(static source => source.Id, StringComparer.OrdinalIgnoreCase);
        AddPluginModelProviderSources(map);
        sources.Clear();
        sources.AddRange(map.Values);
    }

    private void OnChatGptAuthChanged()
    {
        foreach (var key in _discoveryCache.Keys)
        {
            if (_discoveryCache.TryGetValue(key, out var cached) &&
                string.Equals(cached.Result.Provider, ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase))
                _discoveryCache.TryRemove(key, out _);
        }

        SignalReload();
    }

    /// <summary>Injects zero-config synthetic sources for signed-in ChatGPT subscription accounts
    /// not already bound by an explicit configuration source, and synthesizes a ready-to-use
    /// <c>chatgpt</c> profile so signing in makes models usable immediately without editing
    /// <c>maieutics.json</c>.</summary>
    private void AddChatGptSubscriptionSources(
        Dictionary<string, BoundSource> sources,
        List<CandidateProfile> profiles,
        ref string defaultProfileId,
        bool allowDefaultProfile)
    {
        if (_chatGptAuth is null) return;
        if (!_factories.TryGetValue(ChatGptProtocol.ProviderName, out var registeredFactory) ||
            registeredFactory is not ChatGptChatClientFactory factory)
            return;

        var signedInAccounts = _chatGptAuth.ListSignedInAccountNames();
        if (signedInAccounts.Count == 0) return;

        var configuredAccounts = sources.Values
            .Select(static bound => bound.Source)
            .OfType<IChatGptModelSource>()
            .Select(static source => source.Account)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var account in signedInAccounts)
        {
            if (configuredAccounts.Contains(account)) continue;
            var sourceId = ChatGptProtocol.SyntheticSourceId(account);
            if (sources.ContainsKey(sourceId)) continue;
            sources.Add(sourceId, new BoundSource(sourceId, factory.CreateSynthetic(account)));
        }

        var primary = sources.TryGetValue(ChatGptProtocol.DefaultSyntheticSourceId, out var defaultSource) &&
                      defaultSource.Source is IChatGptModelSource
            ? defaultSource
            : sources.Values.FirstOrDefault(bound =>
                bound.Source is IChatGptModelSource chatGpt &&
                signedInAccounts.Contains(chatGpt.Account, StringComparer.OrdinalIgnoreCase));
        if (primary is null || primary.Source is not IChatGptModelSource primaryChatGpt) return;

        var defaultModel = _chatGptAuth.GetDefaultModel(primaryChatGpt.Account);
        if (defaultModel is null) return;

        var profileId = ChatGptProtocol.DefaultSyntheticProfileId;
        if (profiles.All(profile => !string.Equals(profile.Id, profileId, StringComparison.OrdinalIgnoreCase)))
        {
            var settings = ChatClientProfileSettings.Default;
            profiles.Add(new CandidateProfile(
                profileId,
                primary.Id,
                defaultModel.Id,
                primary.Source,
                settings,
                new ProfileKey(
                    NormalizeIdentifier(profileId),
                    NormalizeIdentifier(primary.Id),
                    primary.Source.ProviderName,
                    primary.Source.ClientGenerationKey,
                    defaultModel.Id,
                    settings),
                ContextWindow: defaultModel.ContextWindow));
            if (allowDefaultProfile && string.IsNullOrWhiteSpace(defaultProfileId))
                defaultProfileId = profileId;
        }
    }

    private bool HasMissingChatGptSubscriptionSource(RuntimeSnapshot snapshot, string? sourceId)
    {
        if (_chatGptAuth is null) return false;
        if (!_factories.TryGetValue(ChatGptProtocol.ProviderName, out var registeredFactory) ||
            registeredFactory is not ChatGptChatClientFactory)
            return false;

        var signedInAccounts = _chatGptAuth.ListSignedInAccountNames();
        if (signedInAccounts.Count == 0) return false;

        var coveredAccounts = snapshot.Sources.Values
            .OfType<IChatGptModelSource>()
            .Select(static source => source.Account)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var account in signedInAccounts)
        {
            if (coveredAccounts.Contains(account)) continue;
            var syntheticId = ChatGptProtocol.SyntheticSourceId(account);
            if (sourceId is not null && !string.Equals(syntheticId, sourceId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!snapshot.Sources.ContainsKey(syntheticId))
                return true;
        }

        return false;
    }

    private void AddChatGptSubscriptionSources(List<BoundSource> sources)
    {
        var map = sources.ToDictionary(static source => source.Id, StringComparer.OrdinalIgnoreCase);
        var unusedProfiles = new List<CandidateProfile>();
        var unusedDefault = string.Empty;
        AddChatGptSubscriptionSources(map, unusedProfiles, ref unusedDefault, allowDefaultProfile: false);
        sources.Clear();
        sources.AddRange(map.Values);
    }

    private Candidate CreateCandidate(
        MaieuticsOptions options,
        string defaultProfileId,
        IReadOnlyList<CandidateProfile> profiles,
        IReadOnlyList<BoundSource> sources,
        CapabilityRegistry capabilityRegistry,
        PermissionLayer? appPermissionsDefaults,
        PermissionLayer? workspacePermissionsProfile)
    {
        var key = new RuntimeKey(
            NormalizeIdentifier(defaultProfileId),
            options.SystemPrompt,
            options.Agent.MaxRetainedTurns,
            options.Agent.MaxHistoryBytes,
            options.Agent.AutoCompactionThreshold,
            options.Agent.CompactionRetainTurns,
            options.Agent.CompactionMaxSummaryCharacters,
            options.Agent.CompactionInputCharacters,
            options.Agent.MaxInputCharacters,
            options.Agent.MaxResponseCharacters,
            options.Agent.MaxModelIterationsPerTurn,
            options.Agent.MaxTurnStopContinuations,
            options.Agent.MaxTurnDuration,
            options.Agent.MaxToolCallsPerTurn,
            options.Agent.MaxToolArgumentsBytes,
            options.Agent.MaxInstructionCharacters,
            options.Agent.MaxToolResultBytes,
            options.Agent.MaxToolProgressEventsPerCall,
            options.Agent.EventBufferCapacity,
            ComputePermissionsFingerprint(appPermissionsDefaults, workspacePermissionsProfile),
            PermissionPresets.Parse(options.Permissions.Preset),
            ComputeToolApprovalFingerprint(),
            string.Join('\0', new[] { options.ProcessSandbox.Mode.ToString(), options.ProcessSandbox.ReadMode.ToString(),
                options.ProcessSandbox.BubblewrapPath ?? "" }.Concat(options.ProcessSandbox.BuildCachePaths)),
            ComputePromptsFingerprint(options.Prompts),
            ComputeCompanionFingerprint(options));
        return new Candidate(
            options,
            defaultProfileId,
            profiles,
            sources,
            capabilityRegistry,
            appPermissionsDefaults,
            workspacePermissionsProfile,
            key);
    }

    private static void NormalizeAgentHistoryLimit(IConfigurationSection root, MaieuticsOptions options)
    {
        var agent = root.GetSection("Agent");
        var configuredKeys = agent.GetChildren()
            .Select(static section => section.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasMaxHistoryBytes = configuredKeys.Contains("MaxHistoryBytes");
        var hasMaxHistoryCharacters = configuredKeys.Contains("MaxHistoryCharacters");
        if (hasMaxHistoryBytes && hasMaxHistoryCharacters)
            throw new InvalidOperationException(
                "Maieutics:Agent:MaxHistoryBytes cannot be combined with legacy MaxHistoryCharacters.");

        if (!hasMaxHistoryCharacters) return;

        if (options.Agent.MaxHistoryCharacters is not { } maxHistoryCharacters)
            throw new InvalidOperationException(
                "Legacy Maieutics:Agent:MaxHistoryCharacters must be an integer.");

        try
        {
            options.Agent.MaxHistoryBytes = checked(maxHistoryCharacters * 2);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                "Legacy Maieutics:Agent:MaxHistoryCharacters is too large to convert to MaxHistoryBytes.",
                exception);
        }
    }

    private static string ComputePromptsFingerprint(MaieuticsPromptsOptions prompts)
    {
        var builder = new StringBuilder();
        foreach (var (id, contributor) in prompts.Contributors.OrderBy(static pair => pair.Key,
                     StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(id).Append('\0')
                .Append(contributor.Enabled).Append('\0')
                .Append(contributor.Phase).Append('\0')
                .Append(contributor.Priority).Append('\0')
                .Append(contributor.MaxCharacters).Append('\0')
                .Append(contributor.RawOptions?.GetRawText()).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string ComputeCompanionFingerprint(MaieuticsOptions options)
    {
        var builder = new StringBuilder();
        builder.Append(options.SessionTitle.Provider).Append('\0');
        builder.Append(options.Plugins.ModelComplete.MaxConcurrentPerPlugin).Append('\0')
            .Append(options.Plugins.ModelComplete.MaxOutputTokens).Append('\0')
            .Append(options.Plugins.ModelComplete.TimeoutSeconds).Append('\0');
        foreach (var (id, settings) in options.Plugins.Settings.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
            builder.Append("setting:").Append(id).Append('\0').Append(settings.GetRawText()).Append('\n');
        foreach (var (id, values) in options.Plugins.ConfigurationOverrides.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
            foreach (var (path, value) in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                builder.Append("setting-override:").Append(id).Append('\0').Append(path).Append('\0')
                    .Append(value).Append('\n');
        foreach (var (name, profile) in options.Subagents.Profiles.OrderBy(
                     static pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append(name).Append('\0')
                .Append(profile.Enabled).Append('\0')
                .Append(profile.Description).Append('\0')
                .Append(profile.Instructions).Append('\0')
                .Append(profile.Tools is null ? "null" : string.Join(',', profile.Tools)).Append('\0')
                .Append(profile.ExcludeTools is null ? "null" : string.Join(',', profile.ExcludeTools)).Append('\0')
                .Append(profile.MaxTurnDurationSeconds).Append('\0')
                .Append(profile.MaxDepth).Append('\n');
        }

        foreach (var (id, contributor) in options.Compaction.Contributors.OrderBy(
                     static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            builder.Append(id).Append('\0').Append(contributor.Enabled).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void BindPromptContributorOptions(
        IConfigurationSection section,
        Dictionary<string, MaieuticsPromptContributorOptions> contributors)
    {
        contributors.Clear();
        foreach (var child in section.GetChildren())
            BindPromptContributorOptions("", child, contributors);
    }

    private static readonly HashSet<string> PromptContributorFieldNames =
        new(StringComparer.OrdinalIgnoreCase) { "Enabled", "Phase", "Priority", "MaxCharacters", "Options" };

    private static readonly HashSet<string> CompactionContributorFieldNames =
        new(StringComparer.OrdinalIgnoreCase) { "Enabled" };

    private static void BindExplicitEmptySubagentToolArrays(
        IConfigurationSection root,
        MaieuticsOptions options)
    {
        foreach (var section in root.GetSection("Subagents:Profiles").GetChildren())
        {
            if (!options.Subagents.Profiles.TryGetValue(section.Key, out var profile))
            {
                profile = new MaieuticsSubagentProfileOptions();
                options.Subagents.Profiles[section.Key] = profile;
            }

            if (IsExplicitEmptyArray(section.GetSection("Tools"))) profile.Tools = [];
            if (IsExplicitEmptyArray(section.GetSection("ExcludeTools"))) profile.ExcludeTools = [];
        }
    }

    private static bool IsExplicitEmptyArray(IConfigurationSection section) =>
        section.Exists() && section.Value is { Length: 0 } && !section.GetChildren().Any();

    private static void BindCompactionContributorOptions(
        IConfigurationSection section,
        Dictionary<string, MaieuticsCompactionContributorOptions> contributors)
    {
        contributors.Clear();
        foreach (var child in section.GetChildren())
            BindCompactionContributorOptions("", child, contributors);
    }

    private static void BindCompactionContributorOptions(
        string prefix,
        IConfigurationSection section,
        Dictionary<string, MaieuticsCompactionContributorOptions> contributors)
    {
        var id = prefix.Length == 0 ? section.Key : $"{prefix}:{section.Key}";
        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            if (section.Value is null) return;
            throw new InvalidOperationException(
                $"Compaction contributor '{id}' must be configured as an object, not a scalar value.");
        }

        if (!children.Any(child => CompactionContributorFieldNames.Contains(child.Key)))
        {
            foreach (var child in children)
                BindCompactionContributorOptions(id, child, contributors);
            return;
        }

        var options = new MaieuticsCompactionContributorOptions();
        foreach (var child in children)
        {
            if (child.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is null || !bool.TryParse(child.Value, out var enabled))
                    throw new InvalidOperationException(
                        $"Compaction contributor '{id}' has an invalid Enabled value; use true or false.");
                options.Enabled = enabled;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Compaction contributor '{id}' has an unknown option '{child.Key}'.");
            }
        }

        contributors[id] = options;
    }

    private static void BindPromptContributorOptions(
        string prefix,
        IConfigurationSection section,
        Dictionary<string, MaieuticsPromptContributorOptions> contributors)
    {
        var id = prefix.Length == 0 ? section.Key : $"{prefix}:{section.Key}";
        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            if (section.Value is null) return;
            throw new InvalidOperationException(
                $"Prompt contributor '{id}' must be configured as an object, not a scalar value.");
        }

        if (!children.Any(child => PromptContributorFieldNames.Contains(child.Key)))
        {
            foreach (var child in children)
                BindPromptContributorOptions(id, child, contributors);
            return;
        }

        var options = new MaieuticsPromptContributorOptions();
        foreach (var child in children)
        {
            if (child.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is null || !bool.TryParse(child.Value, out var enabled))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Enabled value; use true or false.");
                options.Enabled = enabled;
            }
            else if (child.Key.Equals("Phase", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any())
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Phase value; use a phase name string.");
                options.Phase = child.Value;
            }
            else if (child.Key.Equals("Priority", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any() ||
                    child.Value is not null &&
                    (!int.TryParse(child.Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var priority) || priority is < -1_000 or > 1_000))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid Priority value; use an integer between -1000 and 1000.");
                options.Priority = child.Value is null ? null : int.Parse(child.Value,
                    NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
            else if (child.Key.Equals("MaxCharacters", StringComparison.OrdinalIgnoreCase))
            {
                if (child.GetChildren().Any() ||
                    child.Value is not null &&
                    (!int.TryParse(child.Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var maxCharacters) || maxCharacters < 1))
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' has an invalid MaxCharacters value; use a positive integer.");
                options.MaxCharacters = child.Value is null ? null : int.Parse(child.Value,
                    NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
            else if (child.Key.Equals("Options", StringComparison.OrdinalIgnoreCase))
            {
                if (child.Value is not null)
                    throw new InvalidOperationException(
                        $"Prompt contributor '{id}' Options must be a JSON object.");
                if (child.GetChildren().Any())
                {
                    var parsed = SerializeSection(child);
                    if (parsed.ValueKind != JsonValueKind.Object)
                        throw new InvalidOperationException(
                            $"Prompt contributor '{id}' Options must be a JSON object.");
                    options.RawOptions = parsed;
                }
            }
            else
            {
                throw new InvalidOperationException(
                    $"Prompt contributor '{id}' has an unknown option '{child.Key}'.");
            }
        }

        contributors[id] = options;
    }

    private static JsonElement SerializeSection(IConfigurationSection section)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteSection(writer, section);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteSection(Utf8JsonWriter writer, IConfigurationSection section,
        bool stringifyScalar = false)
    {
        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            WriteScalar(writer, section.Value, stringifyScalar);
            return;
        }

        if (children.All(static child => int.TryParse(child.Key, out _)))
        {
            writer.WriteStartArray();
            foreach (var child in children.OrderBy(static child => int.Parse(child.Key)))
                WriteSection(writer, child, stringifyScalar: true);
            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();
        foreach (var child in children)
        {
            writer.WritePropertyName(child.Key);
            WriteSection(writer, child, stringifyScalar: false);
        }

        writer.WriteEndObject();
    }

    private static void WriteScalar(Utf8JsonWriter writer, string? value, bool stringify = false)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (stringify)
        {
            writer.WriteStringValue(value);
            return;
        }

        if (bool.TryParse(value, out var boolean))
        {
            writer.WriteBooleanValue(boolean);
            return;
        }

        if (!IsCanonicalNumber(value))
        {
            writer.WriteStringValue(value);
            return;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            writer.WriteNumberValue(integer);
            return;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number))
        {
            writer.WriteNumberValue(number);
            return;
        }

        writer.WriteStringValue(value);
    }

    private static bool IsCanonicalNumber(string value)
    {
        if (value.Length == 0) return false;
        var index = 0;
        if (value[0] == '-')
        {
            index = 1;
            if (index == value.Length) return false;
        }

        if (value[index] == '0')
        {
            index++;
            if (index < value.Length && char.IsAsciiDigit(value[index])) return false;
        }
        else if (value[index] is >= '1' and <= '9')
        {
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
        }
        else
        {
            return false;
        }

        if (index < value.Length && value[index] == '.')
        {
            index++;
            var start = index;
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
            if (index == start) return false;
        }

        if (index < value.Length && value[index] is 'e' or 'E')
        {
            index++;
            if (index < value.Length && value[index] is '+' or '-') index++;
            var start = index;
            while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
            if (index == start) return false;
        }

        return index == value.Length;
    }

    private static bool HasSameConfiguration(RuntimeSnapshot snapshot, Candidate candidate)
    {
        if (snapshot.Key != candidate.Key ||
            snapshot.Profiles.Count != candidate.Profiles.Count ||
            snapshot.Sources.Count != candidate.Sources.Count ||
            snapshot.CapabilityRegistry != candidate.CapabilityRegistry)
            return false;

        foreach (var profile in candidate.Profiles)
            if (!snapshot.Profiles.TryGetValue(profile.Id, out var currentProfile) ||
                currentProfile.Key != profile.Key ||
                currentProfile.ContextWindow != profile.ContextWindow)
                return false;

        foreach (var source in candidate.Sources)
            if (!snapshot.Sources.TryGetValue(source.Id, out var currentSource) ||
                !string.Equals(currentSource.ProviderName, source.Source.ProviderName,
                    StringComparison.OrdinalIgnoreCase) ||
                !Equals(currentSource.ClientGenerationKey, source.Source.ClientGenerationKey))
                return false;

        return true;
    }

    private static IConfigurationSection MergeLegacySourceSections(
        IConfigurationSection legacy,
        IConfigurationSection conventional)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        AddSection(values, legacy);
        AddSection(values, conventional);
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build()
            .GetSection("Source");
    }

    private static void AddSection(Dictionary<string, string?> values, IConfigurationSection section)
    {
        foreach (var pair in section.AsEnumerable(true))
            if (!string.IsNullOrEmpty(pair.Key))
                values[$"Source:{pair.Key}"] = pair.Value;
    }

    private static string ValidateIdentifier(string? value, string kind)
    {
        try
        {
            return new AgentModelProfileId(value ?? string.Empty).Value;
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"The model {kind} identifier is invalid.", kind, exception);
        }
    }

    private static string NormalizeIdentifier(string value)
    {
        return value.ToUpperInvariant();
    }

    private static long? ParseContextWindow(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new InvalidOperationException(
                "A model profile ContextWindow must be a positive integer token count.");
        return value;
    }

    private static void ValidateKeys(IConfigurationSection section, params string[] allowed)
    {
        var allowedKeys = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = section.GetChildren().FirstOrDefault(child => !allowedKeys.Contains(child.Key));
        if (unknown is not null)
            throw new InvalidOperationException(
                $"Configuration field '{unknown.Path}' is not valid for a model profile.");
    }

    /// <summary>Reads an optional integer profile field. A present but non-numeric value fails
    /// the candidate instead of being silently treated as absent.</summary>
    private static int? BindNullableInt(IConfigurationSection section, string name)
    {
        var raw = section[name];
        if (raw is null) return null;
        if (!int.TryParse(raw, out var value))
            throw new InvalidOperationException(
                $"The model profile field '{section.Path}:{name}' must be an integer.");
        return value;
    }

    private static void ValidateBoundSource(
        IConfiguredChatClientFactory factory,
        IConfiguredChatClientSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!string.Equals(factory.ProviderName, source.ProviderName, StringComparison.OrdinalIgnoreCase) &&
            !(string.Equals(factory.ProviderName, "Plugin", StringComparison.OrdinalIgnoreCase) &&
              source.ProviderName.StartsWith("Plugin:", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                $"Provider factory '{factory.ProviderName}' returned source '{source.ProviderName}'.");

        ArgumentNullException.ThrowIfNull(source.ClientGenerationKey);
    }

    private void ValidateConfigurationFileSyntax()
    {
        if (_configurationFile.Path is not { } path || !File.Exists(path)) return;

        using var stream = OpenConfigurationRead(path);
        using var _ = JsonDocument.Parse(stream);
    }

    private Dictionary<string, JsonElement> LoadRawPluginSettings()
    {
        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (_configurationFile.Path is not { } path || !File.Exists(path)) return settings;
        using var stream = OpenConfigurationRead(path);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(root, MaieuticsOptions.SectionName, out var maieutics) ||
            maieutics.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(maieutics, "Plugins", out var plugins) ||
            plugins.ValueKind != JsonValueKind.Object) return settings;
        if (!TryGetPropertyIgnoreCase(plugins, "Settings", out var values)) return settings;
        if (values.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Maieutics:Plugins:Settings must be a JSON object keyed by plugin id.");

        foreach (var property in values.EnumerateObject())
            settings[property.Name] = property.Value.Clone();
        return settings;
    }

    private Dictionary<string, Dictionary<string, string>> LoadPluginSettingOverrides(
        Dictionary<string, JsonElement> rawSettings)
    {
        var overrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var section = _configuration.GetSection($"{MaieuticsOptions.SectionName}:Plugins:Settings");
        foreach (var pair in section.AsEnumerable())
        {
            if (pair.Value is null || pair.Key.Length <= section.Path.Length) continue;
            var relative = pair.Key[(section.Path.Length + 1)..];
            if (relative.Length == 0) continue;
            var pluginId = ResolvePluginIdPrefix(relative, rawSettings);
            if (pluginId.Length == 0 && relative.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
            {
                var secondColon = relative.IndexOf(':', "builtin:".Length);
                if (secondColon > "builtin:".Length) pluginId = relative[..secondColon];
            }

            var separator = pluginId.Length;
            if (separator >= relative.Length || relative[separator] != ':') pluginId = NextSegment(relative);
            var path = relative.Length > pluginId.Length ? relative[(pluginId.Length + 1)..] : string.Empty;
            if (pluginId.Length == 0 || path.Length == 0) continue;
            if (!overrides.TryGetValue(pluginId, out var values))
            {
                values = new Dictionary<string, string>(StringComparer.Ordinal);
                overrides[pluginId] = values;
            }

            values[path] = pair.Value;
        }

        return overrides;
    }

    private static string ResolvePluginIdPrefix(
        string relative,
        Dictionary<string, JsonElement> rawSettings)
    {
        var best = string.Empty;
        foreach (var id in rawSettings.Keys)
            if (relative.Length > id.Length && relative[id.Length] == ':' &&
                relative.StartsWith(id, StringComparison.OrdinalIgnoreCase) && id.Length > best.Length)
                best = id;
        return best;
    }

    private static string NextSegment(string relative)
    {
        var index = relative.IndexOf(':');
        return index < 0 ? relative : relative[..index];
    }

    private void LoadRawPromptContributorOptions(
        Dictionary<string, MaieuticsPromptContributorOptions> contributors)
    {
        if (_configurationFile.Path is not { } path || !File.Exists(path)) return;
        using var stream = OpenConfigurationRead(path);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(root, MaieuticsOptions.SectionName, out var maieutics) ||
            maieutics.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(maieutics, "Prompts", out var prompts) ||
            prompts.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(prompts, "Contributors", out var values) ||
            values.ValueKind != JsonValueKind.Object) return;

        foreach (var contributor in values.EnumerateObject())
        {
            if (contributor.Value.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(contributor.Value, "Options", out var options) ||
                options.ValueKind != JsonValueKind.Object) continue;
            var key = contributors.Keys.FirstOrDefault(id =>
                string.Equals(id, contributor.Name, StringComparison.OrdinalIgnoreCase));
            if (key is not null) contributors[key].RawSourceOptions = options.Clone();
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }

        value = default;
        return false;
    }

    private static JsonElement? FindRawPluginSettings(MaieuticsPluginsOptions plugins, string pluginId)
    {
        if (plugins.Settings.TryGetValue(pluginId, out var exact)) return exact;
        foreach (var (id, value) in plugins.Settings)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static JsonElement? FindLegacyPromptOptions(MaieuticsPromptsOptions prompts, string pluginId)
    {
        if (prompts.Contributors.TryGetValue(pluginId, out var exact))
            return exact.RawSourceOptions ?? exact.RawOptions;
        foreach (var (id, options) in prompts.Contributors)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase))
                return options.RawSourceOptions ?? options.RawOptions;
        return null;
    }

    private static Dictionary<string, string>? FindPluginSettingOverrides(
        MaieuticsPluginsOptions plugins,
        string pluginId)
    {
        if (plugins.ConfigurationOverrides.TryGetValue(pluginId, out var exact)) return exact;
        foreach (var (id, values) in plugins.ConfigurationOverrides)
            if (string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase)) return values;
        return null;
    }

    public JsonElement? ResolvePluginSettings(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var hosts = Volatile.Read(ref _pluginHosts);
        var schema = hosts?.FindActiveDescriptor(pluginId)?.SettingsSchema;
        JsonElement effective;
        var diagnostics = new List<string>();
        lock (_gate)
        {
            if (_current is not { } snapshot) return null;
            var raw = FindRawPluginSettings(snapshot.Options.Plugins, pluginId);
            var legacy = FindLegacyPromptOptions(snapshot.Options.Prompts, pluginId);
            var overrides = FindPluginSettingOverrides(snapshot.Options.Plugins, pluginId);
            if (schema is not null)
            {
                effective = schema.Resolve(raw, legacy, diagnostics);
                effective = ApplyTypedSettingOverrides(schema, raw, effective, overrides, diagnostics);
            }
            else
            {
                effective = MergeRawSettings(raw, legacy);
                effective = ApplyUntypedSettingOverrides(effective, raw, overrides);
            }
        }

        foreach (var diagnostic in diagnostics.Distinct(StringComparer.Ordinal))
            _logger.LogWarning("Plugin settings diagnostic for {PluginId}: {Diagnostic}", pluginId, diagnostic);
        return effective;
    }

    private JsonElement ApplyTypedSettingOverrides(
        PluginSettingsSchema schema,
        JsonElement? rawBase,
        JsonElement effective,
        Dictionary<string, string>? overrides,
        List<string> diagnostics)
    {
        if (overrides is not { Count: > 0 }) return effective;
        var root = JsonNode.Parse(effective.GetRawText()) as JsonObject ?? new JsonObject();
        var changed = false;
        foreach (var (relative, text) in overrides)
        {
            var segments = relative.Split(':');
            if (rawBase is { ValueKind: JsonValueKind.Object } raw &&
                TryGetJsonPath(raw, segments, out var rawValue) && rawValue is { } baseValue &&
                baseValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) &&
                ScalarEquals(baseValue, text)) continue;
            if (rawBase is { ValueKind: JsonValueKind.Object } emptyRaw &&
                TryGetJsonPath(emptyRaw, segments, out var emptyRawValue) && emptyRawValue is { } emptyArray &&
                ((emptyArray.ValueKind == JsonValueKind.Array && emptyArray.GetArrayLength() == 0) ||
                 (emptyArray.ValueKind == JsonValueKind.Object && !emptyArray.EnumerateObject().Any())) &&
                text.Length == 0) continue;
            if (!schema.TryCoerceConfigurationPath(segments, text, out var coerced, out var canonical))
            {
                diagnostics.Add(
                    $"Configuration override '{relative}' does not match the declared settingsSchema type and was ignored.");
                continue;
            }

            SetJsonPath(root, canonical, coerced);
            changed = true;
        }

        return changed ? schema.Validate(PluginSettingsSchema.ToElement(root), diagnostics) : effective;
    }

    private static bool ScalarEquals(JsonElement value, string text)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => string.Equals(value.GetString(), text, StringComparison.Ordinal),
            JsonValueKind.Number => value.GetRawText() == text ||
                                    (double.TryParse(value.GetRawText(),
                                         NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out var left) &&
                                     double.TryParse(text, NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out var right) &&
                                     left.Equals(right)),
            JsonValueKind.True or JsonValueKind.False =>
                bool.TryParse(text, out var flag) && flag == value.GetBoolean(),
            _ => false
        };
    }

    private static bool TryGetJsonPath(JsonElement root, string[] segments, out JsonElement? value)
    {
        var current = root;
        foreach (var segment in segments)
        {
            if (current.ValueKind == JsonValueKind.Array &&
                int.TryParse(segment, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index) &&
                index >= 0 && index < current.GetArrayLength())
            {
                current = current[index];
                continue;
            }

            if (current.ValueKind != JsonValueKind.Object)
            {
                value = null;
                return false;
            }

            var found = false;
            foreach (var property in current.EnumerateObject())
            {
                if (!string.Equals(property.Name, segment, StringComparison.OrdinalIgnoreCase)) continue;
                current = property.Value;
                found = true;
                break;
            }

            if (!found)
            {
                value = null;
                return false;
            }
        }

        value = current;
        return true;
    }

    private static JsonElement ApplyUntypedSettingOverrides(
        JsonElement effective,
        JsonElement? rawBase,
        Dictionary<string, string>? overrides)
    {
        if (overrides is not { Count: > 0 }) return effective;
        var root = JsonNode.Parse(effective.GetRawText()) as JsonObject ?? new JsonObject();
        foreach (var (relative, text) in overrides)
        {
            var segments = relative.Split(':');
            if (rawBase is { ValueKind: JsonValueKind.Object } raw &&
                TryGetJsonPath(raw, segments, out var rawValue) && rawValue is { } baseValue &&
                baseValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) &&
                ScalarEquals(baseValue, text)) continue;
            if (!CanSetJsonPath(root, segments)) continue;
            JsonElement parsed;
            try
            {
                using var document = JsonDocument.Parse(text);
                parsed = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                parsed = PluginSettingsSchema.StringElement(text);
            }

            SetJsonPath(root, segments, parsed);
        }

        return PluginSettingsSchema.ToElement(root);
    }

    private static bool CanSetJsonPath(JsonObject root, string[] segments)
    {
        JsonNode? current = root;
        foreach (var segment in segments)
        {
            if (current is JsonArray) return false;
            if (current is not JsonObject node) return false;
            if (!TryGetJsonProperty(node, segment, out _, out current)) return true;
        }

        return current is not JsonArray;
    }

    private static bool TryGetJsonProperty(
        JsonObject node,
        string name,
        out string actualName,
        out JsonNode? value)
    {
        foreach (var property in node)
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                actualName = property.Key;
                value = property.Value;
                return true;
            }

        actualName = name;
        value = null;
        return false;
    }

    private static JsonElement MergeRawSettings(JsonElement? raw, JsonElement? legacy)
    {
        var root = new JsonObject();
        CopySettings(raw, root);
        CopySettings(legacy, root);
        return PluginSettingsSchema.ToElement(root);
    }

    private static void CopySettings(JsonElement? source, JsonObject target)
    {
        if (source is not { ValueKind: JsonValueKind.Object } value) return;
        foreach (var property in value.EnumerateObject())
            target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
    }

    private static void SetJsonPath(JsonObject root, string[] segments, JsonElement value)
    {
        var current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var segment = segments[index];
            if (!TryGetJsonProperty(current, segment, out var actual, out var existing) ||
                existing is not JsonObject next)
            {
                next = new JsonObject();
                current[actual] = next;
            }

            current = next;
        }

        _ = TryGetJsonProperty(current, segments[^1], out var lastActual, out _);
        current[lastActual] = JsonNode.Parse(value.GetRawText());
    }

    // Editors must be able to write or atomically replace the watched file during validation.
    internal static FileStream OpenConfigurationRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private void ObserveCompletedRetirements()
    {
        lock (_gate)
        {
            for (var index = _retiredGenerations.Count - 1; index >= 0; index--)
            {
                var task = _retiredGenerations[index];
                if (!task.IsCompleted) continue;

                _ = task.Exception;
                _retiredGenerations.RemoveAt(index);
            }
        }
    }

    private RuntimeSnapshot GetCurrent()
    {
        return _current ?? throw new ObjectDisposedException(nameof(MaieuticsRuntimeConfiguration));
    }

    private MaieuticsModelProfileSelection CreateModelProfileSelectionLocked(RuntimeSnapshot snapshot)
    {
        var configuredOverride = _sessionOverride as ConfiguredProfileOverride;
        var automaticOverride = _sessionOverride as AutomaticProfileOverride;
        var selectedConfiguredProfileId = configuredOverride?.ProfileId ??
                                          (automaticOverride is null ? snapshot.DefaultProfileId : null);
        var profiles = snapshot.Profiles.Values
            .OrderBy(static profile => profile.Id, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new MaieuticsModelProfileInfo(
                profile.Id,
                profile.SourceId,
                profile.Identity.Provider,
                profile.Identity.Model,
                string.Equals(profile.Id, snapshot.DefaultProfileId, StringComparison.OrdinalIgnoreCase),
                string.Equals(profile.Id, selectedConfiguredProfileId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (automaticOverride is not null) profiles.Add(automaticOverride.ToProfileInfo(true));

        return new MaieuticsModelProfileSelection(
            snapshot.DefaultProfileId,
            automaticOverride?.Selector ?? selectedConfiguredProfileId ?? string.Empty,
            _sessionOverride is not null,
            profiles);
    }

    /// <summary>Resolves one explicit configured profile id (case-insensitive) against the
    /// snapshot, or <see langword="null" /> when it does not resolve. Automatic
    /// <c>@source/model</c> selectors stay a process-level selection.</summary>
    private RuntimeProfileSelection? SelectNamedRuntimeProfile(RuntimeSnapshot snapshot, string profileId)
    {
        foreach (var key in snapshot.Profiles.Keys)
        {
            if (!string.Equals(key, profileId, StringComparison.OrdinalIgnoreCase)) continue;

            var entry = snapshot.Profiles[key];
            return new RuntimeProfileSelection(
                snapshot,
                entry.Generation,
                entry.Identity,
                entry.Capabilities,
                entry.HostedCapabilities,
                entry.MaxBuiltinToolCalls,
                entry.ContextWindow, entry.Key.Settings);
        }

        return null;
    }

    private RuntimeProfileSelection SelectRuntimeProfile(RuntimeSnapshot snapshot)
    {
        if (_sessionOverride is AutomaticProfileOverride automatic)
            return new RuntimeProfileSelection(
                snapshot,
                automatic.Generation,
                automatic.Identity,
                automatic.Capabilities,
                automatic.HostedCapabilities,
                automatic.MaxBuiltinToolCalls,
                automatic.ContextWindow);

        var profileId = _sessionOverride is ConfiguredProfileOverride configured
            ? configured.ProfileId
            : snapshot.DefaultProfileId;
        if (string.IsNullOrEmpty(profileId)) throw new InvalidOperationException("No model profile is configured.");

        var entry = snapshot.Profiles[profileId];
        return new RuntimeProfileSelection(
            snapshot,
            entry.Generation,
            entry.Identity,
            entry.Capabilities,
            entry.HostedCapabilities,
            entry.MaxBuiltinToolCalls,
            entry.ContextWindow, entry.Key.Settings);
    }

    private async Task RollbackRuntimeProfileAcquisitionAsync(
        ProfileGenerationLease? generationLease,
        IReadOnlyList<McpServerGeneration.McpServerLease>? mcpLeases = null)
    {
        foreach (var lease in mcpLeases ?? [])
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception,
                    "An MCP connection lease failed during run-profile acquisition rollback.");
            }

        if (generationLease is null) return;
        try
        {
            await generationLease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception,
                "The model provider lease failed during run-profile acquisition rollback.");
        }
    }

    private static AgentModelProfileId CreateAutomaticProfileId(string sourceId, string model)
    {
        var identity = Encoding.UTF8.GetBytes($"{sourceId}\0{model}");
        var hash = SHA256.HashData(identity);
        return new AgentModelProfileId($"auto-{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}");
    }

    private AgentSessionOptions CreateAgentOptions(
        MaieuticsOptions options,
        int? maxBuiltinToolCalls,
        AgentToolApprovalOptions? toolApproval)
    {
        return new AgentSessionOptions
        {
            Lifecycle = Volatile.Read(ref _pluginHosts)?.CaptureAgentHooks(),
            ToolPreInvoke = Volatile.Read(ref _pluginHosts)?.CaptureToolPreInvokeHook(),
            TurnStop = Volatile.Read(ref _pluginHosts)?.CaptureTurnStopHook(),
            ToolPostInvokeTransform = Volatile.Read(ref _pluginHosts)?.CaptureToolPostInvokeTransformHook(),
            SystemPrompt = options.SystemPrompt,
            MaxRetainedTurns = options.Agent.MaxRetainedTurns,
            MaxHistoryBytes = options.Agent.MaxHistoryBytes,
            AutoCompactionThreshold = options.Agent.AutoCompactionThreshold,
            CompactionRetainTurns = options.Agent.CompactionRetainTurns,
            CompactionMaxSummaryCharacters = options.Agent.CompactionMaxSummaryCharacters,
            CompactionInputCharacters = options.Agent.CompactionInputCharacters,
            MaxInputCharacters = options.Agent.MaxInputCharacters,
            MaxResponseCharacters = options.Agent.MaxResponseCharacters,
            MaxModelIterationsPerTurn = options.Agent.MaxModelIterationsPerTurn,
            MaxTurnStopContinuations = options.Agent.MaxTurnStopContinuations,
            MaxTurnDuration = options.Agent.MaxTurnDuration,
            MaxToolCallsPerTurn = options.Agent.MaxToolCallsPerTurn,
            MaxToolArgumentsBytes = options.Agent.MaxToolArgumentsBytes,
            MaxInstructionCharacters = options.Agent.MaxInstructionCharacters,
            MaxToolResultBytes = options.Agent.MaxToolResultBytes,
            MaxToolProgressEventsPerCall = options.Agent.MaxToolProgressEventsPerCall,
            MaxBuiltinToolCalls = maxBuiltinToolCalls,
            EventBufferCapacity = options.Agent.EventBufferCapacity,
            ToolApproval = toolApproval
        };
    }

    private EndpointProbeEntry? ReadProbe(IConfiguredChatClientSource source, string model) =>
        source is IEndpointProbeSource probeSource
            ? _endpointProbes?.TryGet(probeSource.ProbeEndpointUri.AbsoluteUri, model)
            : null;

    private bool AutomaticProfileMatches(
        RuntimeSnapshot snapshot,
        IConfiguredChatClientSource source,
        AgentModelDescriptor descriptor,
        AgentModelCapabilities capabilities,
        IReadOnlyList<string> hostedCapabilities,
        int? maxBuiltinToolCalls)
    {
        var (resolvedCapabilities, resolvedHosted, resolvedMaxBuiltinToolCalls) =
            ResolveSourceCapabilities(source, snapshot.CapabilityRegistry.Resolve(
                source, descriptor.Id, descriptor, ReadProbe(source, descriptor.Id)));
        return resolvedCapabilities == capabilities &&
               HostedCapabilitiesEqual(resolvedHosted, hostedCapabilities) &&
               resolvedMaxBuiltinToolCalls == maxBuiltinToolCalls;
    }

    private static (AgentModelCapabilities Capabilities, IReadOnlyList<string> HostedCapabilities, int? MaxBuiltinToolCalls)
        ResolveSourceCapabilities(
            IConfiguredChatClientSource source,
            CapabilityResolution resolution)
    {
        var capabilities = source.Capabilities;
        if (source.FormatCapabilities.Contains("ImageInput", StringComparer.Ordinal) &&
            resolution.Effective.Contains("ImageInput", StringComparer.Ordinal))
            capabilities |= AgentModelCapabilities.ImageInput;
        if (source.FormatCapabilities.Contains("DocumentInput", StringComparer.Ordinal) &&
            resolution.Effective.Contains("DocumentInput", StringComparer.Ordinal))
            capabilities |= AgentModelCapabilities.DocumentInput;
        return (capabilities,
            resolution.Effective.Where(static name => name is not ("ImageInput" or "DocumentInput")).ToArray(),
            resolution.MaxBuiltinToolCalls);
    }

    private static bool HostedCapabilitiesEqual(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right)
    {
        return left.SequenceEqual(right, StringComparer.Ordinal);
    }

    PermissionLayer? IPermissionLayerSource.AppDefaults => GetCurrent().AppPermissionsDefaults;

    PermissionLayer? IPermissionLayerSource.WorkspaceProfile => GetCurrent().WorkspacePermissionsProfile;

    PermissionPreset IPermissionLayerSource.Preset
    {
        get
        {
            lock (_gate)
            {
                return _permissionPresetOverride ?? GetCurrent().Key.Preset;
            }
        }
    }

    PermissionPreset IMaieuticsRuntimeConfiguration.ConfiguredPermissionPreset =>
        GetCurrent().Key.Preset;

    PermissionPreset? IMaieuticsRuntimeConfiguration.PermissionPresetOverride
    {
        get
        {
            lock (_gate)
            {
                return _permissionPresetOverride;
            }
        }
    }

    void IMaieuticsRuntimeConfiguration.SetPermissionPreset(PermissionPreset? preset)
    {
        lock (_gate)
        {
            _permissionPresetOverride = preset;
        }
    }

    PermissionLayer? IPermissionLayerSource.GetSessionOverride(AgentSessionId sessionId)
    {
        return _permissionOverrides?.TryGet(sessionId);
    }

    /// <summary>Loads the workspace <c>permissions.json</c> beside the active maieutics.json
    /// (the mcp.json convention). A missing file contributes no layer; an invalid file throws
    /// the loader's typed <see cref="PermissionException"/>, which rejects the reload and keeps
    /// the last-known-good snapshot (ADR 0018 Phase 5 gate).</summary>
    private PermissionLayer? LoadWorkspacePermissionsProfile()
    {
        if (_configurationFile.Path is null) return null;

        var profilePath = Path.Combine(
            Path.GetDirectoryName(_configurationFile.Path)
            ?? throw new InvalidOperationException(
                $"Cannot resolve the directory for '{_configurationFile.Path}'."),
            "permissions.json");
        var layer = PermissionProfileLoader.Load(profilePath);
        return layer.Kinds.Count == 0 ? null : layer;
    }

    private static PermissionLayer? CreatePermissionsDefaultsLayer(MaieuticsPermissionsOptions options)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        AddDefaultsKind(kinds, PermissionKind.Read, options.Read);
        AddDefaultsKind(kinds, PermissionKind.Write, options.Write);
        AddDefaultsKind(kinds, PermissionKind.Net, options.Net);
        AddDefaultsKind(kinds, PermissionKind.Env, options.Env);
        AddDefaultsKind(kinds, PermissionKind.Run, options.Run);
        AddDefaultsKind(kinds, PermissionKind.Ffi, options.Ffi);
        AddDefaultsKind(kinds, PermissionKind.Sys, options.Sys);
        AddDefaultsKind(kinds, PermissionKind.Import, options.Import);
        AddDefaultsKind(kinds, PermissionKind.Instructions, options.Instructions);
        return kinds.Count == 0 ? null : new PermissionLayer { Kinds = kinds };
    }

    private static void AddDefaultsKind(
        Dictionary<PermissionKind, PermissionKindRules> kinds,
        PermissionKind model,
        MaieuticsPermissionKindOptions? options)
    {
        if (options is null ||
            (options.Allow.Count == 0 && options.Deny.Count == 0 && options is { AllowAll: false, DenyAll: false }))
            return;

        kinds[model] = new PermissionKindRules
        {
            AllowAll = options.AllowAll,
            DenyAll = options.DenyAll,
            Allow = [.. options.Allow],
            Deny = [.. options.Deny]
        };
    }

    /// <summary>A canonical fingerprint of the two configuration-owned permission layers. It
    /// rides the runtime key so a reload whose permissions changed rebuilds the snapshot, while
    /// an unchanged pair short-circuits.</summary>
    private static string ComputePermissionsFingerprint(PermissionLayer? appDefaults, PermissionLayer? workspaceProfile)
    {
        var builder = new StringBuilder();
        AppendLayerFingerprint(builder, "app", appDefaults);
        AppendLayerFingerprint(builder, "workspace", workspaceProfile);
        return builder.ToString();
    }

    private static void AppendLayerFingerprint(StringBuilder builder, string name, PermissionLayer? layer)
    {
        builder.Append(name).Append(':');
        if (layer is null)
        {
            builder.Append("none;");
            return;
        }

        foreach (var (kind, rules) in layer.Kinds.OrderBy(static pair => (int)pair.Key))
        {
            builder.Append((int)kind).Append("|a:");
            if (rules.AllowAll) builder.Append('*');
            foreach (var entry in rules.Allow.OrderBy(static value => value, StringComparer.Ordinal))
                builder.Append(entry).Append(',');
            builder.Append("|d:");
            if (rules.DenyAll) builder.Append('*');
            foreach (var entry in rules.Deny.OrderBy(static value => value, StringComparer.Ordinal))
                builder.Append(entry).Append(',');
            builder.Append("|f:").Append(rules.AllowAll ? '1' : '0').Append(rules.DenyAll ? '1' : '0').Append(';');
        }
    }

    private static IReadOnlyDictionary<string, IConfiguredChatClientFactory> CreateFactoryRegistry(
        IEnumerable<IConfiguredChatClientFactory> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new Dictionary<string, IConfiguredChatClientFactory>(StringComparer.OrdinalIgnoreCase);
        foreach (var factory in source)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentException.ThrowIfNullOrWhiteSpace(factory.ProviderName);
            if (!result.TryAdd(factory.ProviderName, factory))
                throw new InvalidOperationException(
                    $"A chat client provider named '{factory.ProviderName}' is already registered.");
        }

        return result;
    }

    private sealed record Candidate(
        MaieuticsOptions Options,
        string DefaultProfileId,
        IReadOnlyList<CandidateProfile> Profiles,
        IReadOnlyList<BoundSource> Sources,
        CapabilityRegistry CapabilityRegistry,
        PermissionLayer? AppPermissionsDefaults,
        PermissionLayer? WorkspacePermissionsProfile,
        RuntimeKey Key);

    private sealed record CandidateProfile(
        string Id,
        string SourceId,
        string Model,
        IConfiguredChatClientSource Source,
        ChatClientProfileSettings Settings,
        ProfileKey Key,
        long? ContextWindow);

    private sealed record BoundSource(string Id, IConfiguredChatClientSource Source);

    private sealed record ProfileKey(
        string ProfileId,
        string SourceId,
        string ProviderName,
        object ClientGenerationKey,
        string Model,
        ChatClientProfileSettings Settings);

    private sealed record RuntimeKey(
        string DefaultProfileId,
        string? SystemPrompt,
        int MaxRetainedTurns,
        int MaxHistoryBytes,
        double AutoCompactionThreshold,
        int CompactionRetainTurns,
        int CompactionMaxSummaryCharacters,
        int CompactionInputCharacters,
        int MaxInputCharacters,
        int MaxResponseCharacters,
        int MaxModelIterationsPerTurn,
        int MaxTurnStopContinuations,
        TimeSpan MaxTurnDuration,
        int MaxToolCallsPerTurn,
        int MaxToolArgumentsBytes,
        int MaxInstructionCharacters,
        int MaxToolResultBytes,
        int MaxToolProgressEventsPerCall,
        int EventBufferCapacity,
        string PermissionsFingerprint,
        PermissionPreset Preset,
        string ToolApprovalFingerprint,
        string SandboxFingerprint,
        string PromptsFingerprint,
        string CompanionFingerprint);

    private sealed record RuntimeSnapshot(
        long Version,
        MaieuticsOptions Options,
        string DefaultProfileId,
        IReadOnlyDictionary<string, ProfileEntry> Profiles,
        IReadOnlyDictionary<string, IConfiguredChatClientSource> Sources,
        CapabilityRegistry CapabilityRegistry,
        PermissionLayer? AppPermissionsDefaults,
        PermissionLayer? WorkspacePermissionsProfile,
        RuntimeKey Key);

    private sealed record ProfileEntry(
        string Id,
        string SourceId,
        ProfileKey Key,
        AgentModelIdentity Identity,
        AgentModelCapabilities Capabilities,
        IReadOnlyList<string> HostedCapabilities,
        int? MaxBuiltinToolCalls,
        long? ContextWindow,
        ProfileGeneration Generation);

    private abstract class ProfileOverride;

    private sealed class ConfiguredProfileOverride(string profileId) : ProfileOverride
    {
        internal string ProfileId { get; } = profileId;
    }

    private sealed class AutomaticProfileOverride(
        AutomaticProfileCandidate candidate,
        ProfileGeneration generation) : ProfileOverride
    {
        internal string Selector { get; } = candidate.Selector;

        internal string SourceId { get; } = candidate.SourceId;

        internal string Provider { get; } = candidate.Provider;

        internal string Model { get; } = candidate.Model;

        internal AgentModelDescriptor Descriptor { get; } = candidate.Descriptor;

        internal long? ContextWindow => Descriptor.ContextWindow is > 0 ? Descriptor.ContextWindow : null;

        internal object ClientGenerationKey { get; } = candidate.ClientGenerationKey;

        internal AgentModelCapabilities Capabilities { get; } = candidate.Capabilities;

        internal IReadOnlyList<string> HostedCapabilities { get; } = candidate.HostedCapabilities;

        internal int? MaxBuiltinToolCalls { get; } = candidate.MaxBuiltinToolCalls;

        internal ProfileGeneration Generation { get; } = generation;

        internal AgentModelIdentity Identity { get; } = new(
            CreateAutomaticProfileId(candidate.SourceId, candidate.Model),
            candidate.Provider,
            candidate.Model);

        internal bool Matches(AutomaticProfileCandidate other)
        {
            return string.Equals(SourceId, other.SourceId, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Model, other.Model, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Provider, other.Provider, StringComparison.OrdinalIgnoreCase) &&
                   Equals(ClientGenerationKey, other.ClientGenerationKey) &&
                   Descriptor.ContextWindow == other.Descriptor.ContextWindow &&
                   Capabilities == other.Capabilities &&
                   HostedCapabilitiesEqual(HostedCapabilities, other.HostedCapabilities) &&
                   MaxBuiltinToolCalls == other.MaxBuiltinToolCalls;
        }

        internal MaieuticsModelProfileInfo ToProfileInfo(bool isSelected)
        {
            return new MaieuticsModelProfileInfo(
                Selector,
                SourceId,
                Provider,
                Model,
                false,
                isSelected,
                true);
        }
    }

    private sealed record AutomaticProfileCandidate(
        string Selector,
        string SourceId,
        string Provider,
        string Model,
        object ClientGenerationKey,
        AgentModelCapabilities Capabilities,
        IReadOnlyList<string> HostedCapabilities,
        int? MaxBuiltinToolCalls,
        IReadOnlyList<string> ResolvedCapabilities,
        IConfiguredChatClientSource Source,
        AgentModelDescriptor Descriptor)
    {
        internal MaieuticsModelProfileInfo ToProfileInfo(bool isSelected)
        {
            return new MaieuticsModelProfileInfo(
                Selector,
                SourceId,
                Provider,
                Model,
                false,
                isSelected,
                true);
        }
    }

    private sealed record RuntimeProfileSelection(
        RuntimeSnapshot Snapshot,
        ProfileGeneration Generation,
        AgentModelIdentity Identity,
        AgentModelCapabilities Capabilities,
        IReadOnlyList<string> HostedCapabilities,
        int? MaxBuiltinToolCalls,
        long? ContextWindow,
        ChatClientProfileSettings? Settings = null);

    private sealed class RuntimeProfileLease(
        ProfileGenerationLease generationLease,
        IReadOnlyList<McpServerGeneration.McpServerLease> mcpLeases,
        AgentRunProfile profile) : IAgentRunProfileLease
    {
        private readonly TaskCompletionSource _disposal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _disposed;

        public AgentRunProfile Profile { get; } = profile;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _ = DisposeCoreAsync();

            return new ValueTask(_disposal.Task);
        }

        private async Task DisposeCoreAsync()
        {
            try
            {
                var releases = mcpLeases
                    .Select(static lease => lease.DisposeAsync().AsTask())
                    .Append(generationLease.DisposeAsync().AsTask());
                await Task.WhenAll(releases).ConfigureAwait(false);
                _disposal.TrySetResult();
            }
            catch (Exception exception)
            {
                _disposal.TrySetException(exception);
            }
        }
    }

    private sealed class ProfileGeneration(IChatClient client, ILogger logger)
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private int _references = 1;
        private bool _retired;

        internal IChatClient Client { get; } = client ?? throw new ArgumentNullException(nameof(client));

        internal ProfileGenerationLease Acquire()
        {
            lock (_gate)
            {
                if (_retired) throw new ObjectDisposedException(nameof(ProfileGeneration));

                _references = checked(_references + 1);
                return new ProfileGenerationLease(this);
            }
        }

        internal Task Retire()
        {
            var dispose = false;
            lock (_gate)
            {
                if (!_retired)
                {
                    _retired = true;
                    dispose = --_references == 0;
                }
            }

            if (dispose) _ = DisposeClientAsync();

            return _disposed.Task;
        }

        internal ValueTask ReleaseAsync()
        {
            bool dispose;
            lock (_gate)
            {
                // The lease's own Interlocked guard makes an underflow unreachable today; if a
                // future change breaks that, fail loudly instead of silently leaking the
                // provider client.
                if (_references <= 0)
                    throw new InvalidOperationException(
                        "The model profile generation lease was released more times than it was acquired.");

                dispose = --_references == 0 && _retired;
            }

            return dispose ? new ValueTask(DisposeClientAsync()) : ValueTask.CompletedTask;
        }

        private async Task DisposeClientAsync()
        {
            try
            {
                switch (Client)
                {
                    // ReSharper disable once SuspiciousTypeConversion.Global
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "The retired model provider client failed during disposal.");
            }
            finally
            {
                _disposed.TrySetResult();
            }
        }
    }

    private sealed class ProfileGenerationLease(ProfileGeneration generation) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            return Interlocked.Exchange(ref _disposed, 1) == 0
                ? generation.ReleaseAsync()
                : ValueTask.CompletedTask;
        }
    }

    private string? GetSourceCredentialRevision(IConfiguredChatClientSource source) =>
        source is IChatGptModelSource chatGpt ? _chatGptAuth?.GetCredentialRevision(chatGpt.Account) : null;

    private sealed record CachedDiscovery(
        DiscoveredModelGroup Result,
        DateTime CachedAt,
        long ConfigurationVersion,
        object ClientGenerationKey,
        string? CredentialRevision);
}
