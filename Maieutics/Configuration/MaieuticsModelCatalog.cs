using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Plugins;
using Maieutics.Providers;
using Maieutics.Providers.ChatGpt;
using Maieutics.Providers.Plugins;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Maieutics.Configuration;

/// <summary>
///     Owns named model sources, configured profiles, reference-counted provider client
///     generations, process and per-session automatic profile selections, model discovery
///     caching, and endpoint probing. Reads pure configuration snapshots from
///     <see cref="MaieuticsRuntimeConfiguration" /> and declarative model providers from
///     <see cref="PluginHostManager" /> without taking upward dependencies on tools or sessions.
/// </summary>
internal sealed class MaieuticsModelCatalog : IMaieuticsModelProfileController, IAsyncDisposable
{
    private const int AutomaticOverrideCapacity = 8;
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(5);

    private readonly IConfiguration _configuration;
    private readonly MaieuticsRuntimeConfiguration _runtimeConfiguration;
    private readonly IReadOnlyDictionary<string, IConfiguredChatClientFactory> _factories;
    private readonly ILogger<MaieuticsModelCatalog> _logger;
    private readonly PluginHostManager _pluginHosts;
    private readonly EndpointProbeStore _endpointProbes;
    private readonly ChatGptAuthService _chatGptAuth;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, CachedDiscovery> _discoveryCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _retiredGenerations = [];
    private readonly Dictionary<string, AutomaticProfileOverride> _automaticOverrides =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _automaticOverrideOrder = [];

    private ModelSnapshot? _current;
    private ProfileOverride? _sessionOverride;
    private TaskCompletionSource _profileChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public MaieuticsModelCatalog(
        IConfiguration configuration,
        MaieuticsRuntimeConfiguration runtimeConfiguration,
        IEnumerable<IConfiguredChatClientFactory> factories,
        ILogger<MaieuticsModelCatalog> logger,
        PluginHostManager pluginHosts,
        EndpointProbeStore endpointProbes,
        ChatGptAuthService chatGptAuth)
    {
        _configuration = configuration;
        _runtimeConfiguration = runtimeConfiguration;
        _logger = logger;
        _pluginHosts = pluginHosts;
        _endpointProbes = endpointProbes;
        _chatGptAuth = chatGptAuth;
        _factories = CreateFactoryRegistry(factories);

        _ = PrepareCandidate(runtimeConfiguration.Snapshot);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        IConfiguredChatClientSource[] sources;
        ProfileGeneration[] generations;
        Task[] retired;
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
            sources = _current?.Sources.Values.ToArray() ?? [];
            _current = null;
            _sessionOverride = null;
            retired = _retiredGenerations.ToArray();
        }

        foreach (var source in sources) source.Dispose();
        var currentRetirements = generations.Select(static generation => generation.Retire());
        await Task.WhenAll(retired.Concat(currentRetirements)).ConfigureAwait(false);
    }

    internal async Task InitializeAsync(
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot configSnapshot,
        CancellationToken cancellationToken)
    {
        var candidate = PrepareCandidate(configSnapshot);
        var snapshot = await BuildSnapshotAsync(candidate, null, configSnapshot.Version, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _current = snapshot;
                snapshot = null;
            }
        }
        finally
        {
            if (snapshot is not null) await RetireSnapshotAsync(snapshot).ConfigureAwait(false);
        }
    }

    internal ModelCandidate PrepareCandidate(
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot configSnapshot)
    {
        var root = _configuration.GetSection(MaieuticsOptions.SectionName);
        var capabilityRegistry = configSnapshot.CapabilityRegistry;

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
            return new ModelCandidate(
                configSnapshot,
                syntheticDefault,
                syntheticProfiles,
                syntheticSources.Values.ToArray(),
                capabilityRegistry);
        }

        return hasNewSchema
            ? CreateNamedCandidate(root, configSnapshot)
            : CreateLegacyCandidate(root, configSnapshot);
    }

    internal bool HasSameModelConfiguration(ModelCandidate candidate)
    {
        lock (_gate)
        {
            if (_current is not { } snapshot) return false;
            return HasSameModelConfigurationLocked(snapshot, candidate);
        }
    }

    internal async Task<ModelSnapshot> BuildReloadSnapshotAsync(
        ModelCandidate candidate,
        long version,
        CancellationToken cancellationToken)
    {
        ModelSnapshot? previous;
        lock (_gate)
        {
            previous = GetCurrent();
        }

        return await BuildSnapshotAsync(candidate, previous, version, cancellationToken).ConfigureAwait(false);
    }

    internal (string? RemovedOverride, List<string>? RemovedRegistered) CommitSnapshot(ModelSnapshot replacement)
    {
        IConfiguredChatClientSource[] replacedSources;
        string? removedOverride = null;
        List<string>? removedRegistered = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var previous = GetCurrent();
            replacedSources = previous.Sources.Values
                .Except<IConfiguredChatClientSource>(replacement.Sources.Values, ReferenceEqualityComparer.Instance)
                .ToArray();
            _current = replacement;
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

        foreach (var source in replacedSources) source.Dispose();
        ObserveCompletedRetirements();
        return (removedOverride, removedRegistered);
    }

    internal static Task RetireSnapshotAsync(ModelSnapshot snapshot)
    {
        foreach (var source in snapshot.Sources.Values) source.Dispose();
        var modelRetirements = snapshot.CreatedGenerations
            .Select(static generation => generation.Retire());
        return Task.WhenAll(modelRetirements);
    }

    internal void ClearChatGptDiscoveryCache()
    {
        foreach (var key in _discoveryCache.Keys)
        {
            if (_discoveryCache.TryGetValue(key, out var cached) &&
                string.Equals(cached.Result.Provider, ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase))
                _discoveryCache.TryRemove(key, out _);
        }
    }

    internal ModelClientLease AcquireModel()
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            var selection = SelectRuntimeProfileLocked(snapshot);
            var generationLease = selection.Generation.Acquire();
            return CreateLease(selection, generationLease);
        }
    }

    internal ModelClientLease? AcquireModelProfile(string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        lock (_gate)
        {
            var snapshot = GetCurrent();
            var selection = SelectNamedRuntimeProfileLocked(snapshot, profileId) ??
                            SelectRegisteredAutomaticProfileLocked(snapshot, profileId);
            if (selection is null) return null;
            var generationLease = selection.Generation.Acquire();
            return CreateLease(selection, generationLease);
        }
    }

    internal IReadOnlyList<MaieuticsCapabilityInfo> GetCapabilityInfos()
    {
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

            return capabilityInfos;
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

    public MaieuticsModelProfileSelection GetModelProfileSelection()
    {
        lock (_gate)
        {
            return CreateModelProfileSelectionLocked(GetCurrent());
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
            if (snapshot.Profiles.TryGetValue(profileId, out var profile)) return profile.ContextWindow;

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
                candidate.Source.Create(candidate.Model, ChatClientProfileSettings.Default, candidate.ResolvedCapabilities),
                _logger);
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
                candidate.Source.Create(candidate.Model, ChatClientProfileSettings.Default, candidate.ResolvedCapabilities),
                _logger);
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
            if (!committed)
                lock (_gate)
                {
                    TrackRetirementLocked(generation);
                }

            ObserveCompletedRetirements();
        }

        if (evictedSelectors is not null)
            foreach (var selector in evictedSelectors)
                _logger.LogWarning(
                    "The registered automatic model profile {ProfileId} was evicted to bound the automatic profile registry.",
                    selector);

        return registration.Selector;
    }

    public async ValueTask<IReadOnlyList<DiscoveredModelGroup>> GetDiscoveredModelsAsync(
        string? sourceId = null,
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        ModelSnapshot initialSnapshot;
        lock (_gate)
        {
            initialSnapshot = GetCurrent();
        }

        if (HasMissingChatGptSubscriptionSource(initialSnapshot, sourceId))
            await SynchronizeSyntheticSourcesAsync(cancellationToken).ConfigureAwait(false);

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
        return await Task.WhenAll(targets.Where(static item => item.source is IModelDiscoverySource)
            .Select(item => DiscoverAsync(item.sourceId, item.provider, item.source, item.version))).ConfigureAwait(false);

        async Task<DiscoveredModelGroup> DiscoverAsync(string sid, string provider,
            IConfiguredChatClientSource source, long version)
        {
            var discovery = (IModelDiscoverySource)source;
            var startRevision = GetSourceCredentialRevision(source);
            if (!refresh && _discoveryCache.TryGetValue(sid, out var cached) &&
                now - cached.CachedAt < DiscoveryCacheTtl &&
                cached.ConfigurationVersion == version &&
                Equals(cached.ClientGenerationKey, source.ClientGenerationKey) &&
                string.Equals(cached.CredentialRevision, startRevision, StringComparison.Ordinal))
            {
                return cached.Result;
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

                return group;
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
                return new DiscoveredModelGroup(sid, provider, ModelDiscoveryFailureKind.ProviderError, []);
            }
        }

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
        return _endpointProbes.Save(probeSource.ProbeEndpointUri.AbsoluteUri, resolvedModel, report);
    }

    public IReadOnlyList<EndpointProbeEntry> GetEndpointProbes()
    {
        return _endpointProbes.Snapshot();
    }

    public void ClearEndpointProbes()
    {
        _endpointProbes.Clear();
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
                    _chatGptAuth.GetCachedModels(chatGpt.Account).Count > 0)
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

    private async Task SynchronizeSyntheticSourcesAsync(CancellationToken cancellationToken)
    {
        var configSnapshot = _runtimeConfiguration.Snapshot;
        var candidate = PrepareCandidate(configSnapshot);
        ModelSnapshot previous;
        lock (_gate)
        {
            previous = GetCurrent();
            if (HasSameModelConfigurationLocked(previous, candidate)) return;
        }

        var nextVersion = checked(Math.Max(previous.Version, configSnapshot.Version) + 1);
        var replacement = await BuildSnapshotAsync(candidate, previous, nextVersion, cancellationToken)
            .ConfigureAwait(false);
        var committed = false;
        try
        {
            CommitSnapshot(replacement);
            committed = true;
        }
        finally
        {
            if (!committed) await RetireSnapshotAsync(replacement).ConfigureAwait(false);
        }
    }

    private ModelCandidate CreateNamedCandidate(
        IConfigurationSection root,
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot configSnapshot)
    {
        var options = configSnapshot.Options;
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
            return new ModelCandidate(
                configSnapshot,
                zeroConfigDefault,
                syntheticProfiles,
                sources.Values.ToArray(),
                configSnapshot.CapabilityRegistry);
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
        return new ModelCandidate(
            configSnapshot,
            defaultProfile.Id,
            profiles,
            sources.Values.ToArray(),
            configSnapshot.CapabilityRegistry);
    }

    private ModelCandidate CreateLegacyCandidate(
        IConfigurationSection root,
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot configSnapshot)
    {
        var options = configSnapshot.Options;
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
        return new ModelCandidate(
            configSnapshot,
            profileId,
            [profile],
            sources,
            configSnapshot.CapabilityRegistry);
    }

    private void AddPluginModelProviderSources(Dictionary<string, BoundSource> sources)
    {
        var catalog = _pluginHosts.SnapshotModelProviders();
        foreach (var diagnostic in catalog.Diagnostics)
            _logger.LogWarning("Plugin model provider declaration: {Diagnostic}", diagnostic);

        var configured = sources.Values
            .Select(static bound => bound.Source)
            .OfType<IPluginModelProviderSource>()
            .Select(static provider => (provider.PluginId, provider.ProviderId))
            .ToHashSet();
        foreach (var provider in catalog.Providers)
        {
            if (configured.Contains((provider.PluginId, provider.Id))) continue;
            if (provider.RequiresWorker && !_pluginHosts.PluginHasNetworkAccess(provider.PluginId))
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
                _pluginHosts,
                _endpointProbes,
                message => _logger.LogWarning("{ProviderDiagnostic}", message));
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

    private void AddChatGptSubscriptionSources(
        Dictionary<string, BoundSource> sources,
        List<CandidateProfile> profiles,
        ref string defaultProfileId,
        bool allowDefaultProfile)
    {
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

    private void AddChatGptSubscriptionSources(List<BoundSource> sources)
    {
        var map = sources.ToDictionary(static source => source.Id, StringComparer.OrdinalIgnoreCase);
        var unusedProfiles = new List<CandidateProfile>();
        var unusedDefault = string.Empty;
        AddChatGptSubscriptionSources(map, unusedProfiles, ref unusedDefault, allowDefaultProfile: false);
        sources.Clear();
        sources.AddRange(map.Values);
    }

    private bool HasMissingChatGptSubscriptionSource(ModelSnapshot snapshot, string? sourceId)
    {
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

    private async Task<ModelSnapshot> BuildSnapshotAsync(
        ModelCandidate candidate,
        ModelSnapshot? previous,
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
            return new ModelSnapshot(
                version,
                candidate.ConfigSnapshot,
                candidate.DefaultProfileId,
                entries,
                sourceMap,
                createdProfiles,
                candidate.CapabilityRegistry);
        }
        catch
        {
            foreach (var source in candidate.Sources) source.Source.Dispose();
            var retirements = createdProfiles.Select(static generation => generation.Retire());
            await Task.WhenAll(retirements).ConfigureAwait(false);
            throw;
        }
    }

    private static bool HasSameModelConfigurationLocked(ModelSnapshot snapshot, ModelCandidate candidate)
    {
        if (!string.Equals(
                NormalizeIdentifier(snapshot.DefaultProfileId),
                NormalizeIdentifier(candidate.DefaultProfileId),
                StringComparison.Ordinal) ||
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

    private bool TrySelectConfiguredProfile(string value)
    {
        lock (_gate)
        {
            var snapshot = GetCurrent();
            if (ResolveConfiguredProfileIdLocked(snapshot, value) is not { } profileId) return false;
            if (_sessionOverride is AutomaticProfileOverride automatic) TrackRetirementLocked(automatic.Generation);
            _sessionOverride = new ConfiguredProfileOverride(profileId);
            NotifyProfileChangeLocked();
            return true;
        }
    }

    private string? ResolveConfiguredProfileIdLocked(ModelSnapshot snapshot, string value)
    {
        if (snapshot.Profiles.TryGetValue(value, out var exact)) return exact.Id;

        var modelMatches = snapshot.Profiles.Values
            .Where(profileEntry => string.Equals(
                profileEntry.Identity.Model,
                value,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(static profileEntry => profileEntry.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return modelMatches.Length switch
        {
            0 => null,
            1 => modelMatches[0].Id,
            _ => throw new ArgumentException(
                $"The model '{value}' matches multiple configured model profiles: " +
                $"{string.Join(", ", modelMatches.Select(static match => $"'{match.Id}'"))}. " +
                "Use a profile ID.",
                nameof(value))
        };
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

    private IReadOnlyList<AutomaticProfileCandidate> GetAutomaticProfileCandidates(
        ModelSnapshot snapshot,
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

        return candidates.Values
            .OrderBy(static candidate => candidate.Selector, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private RuntimeProfileSelection? SelectNamedRuntimeProfileLocked(ModelSnapshot snapshot, string profileId)
    {
        if (snapshot.Profiles.TryGetValue(profileId, out var entry))
        {
            return new RuntimeProfileSelection(
                snapshot,
                entry.Generation,
                entry.Identity,
                entry.Capabilities,
                entry.HostedCapabilities,
                entry.MaxBuiltinToolCalls,
                entry.ContextWindow,
                entry.Key.Settings);
        }

        return null;
    }

    private RuntimeProfileSelection? SelectRegisteredAutomaticProfileLocked(
        ModelSnapshot snapshot,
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

    private RuntimeProfileSelection SelectRuntimeProfileLocked(ModelSnapshot snapshot)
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
            entry.ContextWindow,
            entry.Key.Settings);
    }

    private static ModelClientLease CreateLease(
        RuntimeProfileSelection selection,
        ProfileGenerationLease generationLease)
    {
        return new ModelClientLease(
            generationLease,
            selection.Generation.Client,
            selection.Identity,
            selection.Capabilities,
            selection.HostedCapabilities,
            selection.MaxBuiltinToolCalls,
            selection.ContextWindow,
            selection.Settings,
            selection.Snapshot.ConfigSnapshot.Options,
            selection.Snapshot.ConfigSnapshot.ToolApprovalPolicy);
    }

    private MaieuticsModelProfileSelection CreateModelProfileSelectionLocked(ModelSnapshot snapshot)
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

    private bool AutomaticOverrideValidLocked(ModelSnapshot snapshot, AutomaticProfileOverride automatic)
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

    private bool AutomaticProfileMatches(
        ModelSnapshot snapshot,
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

    private void RemoveAutomaticOverrideLocked(AutomaticProfileOverride automatic, bool notify = true)
    {
        _automaticOverrides.Remove(automatic.Selector);
        _automaticOverrideOrder.Remove(automatic.Selector);
        TrackRetirementLocked(automatic.Generation);
        if (notify) NotifyProfileChangeLocked();
    }

    private void NotifyProfileChangeLocked()
    {
        var changed = _profileChanged;
        _profileChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    private void TrackRetirementLocked(ProfileGeneration generation)
    {
        _retiredGenerations.Add(generation.Retire());
    }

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

    private ModelSnapshot GetCurrent()
    {
        return _current ?? throw new ObjectDisposedException(nameof(MaieuticsModelCatalog));
    }

    private EndpointProbeEntry? ReadProbe(IConfiguredChatClientSource source, string model) =>
        source is IEndpointProbeSource probeSource
            ? _endpointProbes.TryGet(probeSource.ProbeEndpointUri.AbsoluteUri, model)
            : null;

    private string? GetSourceCredentialRevision(IConfiguredChatClientSource source) =>
        source is IChatGptModelSource chatGpt ? _chatGptAuth.GetCredentialRevision(chatGpt.Account) : null;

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

    private static string NormalizeIdentifier(string value) => value.ToUpperInvariant();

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

    private static AgentModelProfileId CreateAutomaticProfileId(string sourceId, string model)
    {
        var identity = Encoding.UTF8.GetBytes($"{sourceId}\0{model}");
        var hash = SHA256.HashData(identity);
        return new AgentModelProfileId($"auto-{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}");
    }

    internal sealed class ModelClientLease(
        ProfileGenerationLease generationLease,
        IChatClient chatClient,
        AgentModelIdentity identity,
        AgentModelCapabilities capabilities,
        IReadOnlyList<string> hostedCapabilities,
        int? maxBuiltinToolCalls,
        long? contextWindow,
        ChatClientProfileSettings? settings,
        MaieuticsOptions options,
        AgentToolApprovalPolicy toolApprovalPolicy) : IAsyncDisposable
    {
        internal IChatClient ChatClient { get; } = chatClient;
        internal AgentModelIdentity Identity { get; } = identity;
        internal AgentModelCapabilities Capabilities { get; } = capabilities;
        internal IReadOnlyList<string> HostedCapabilities { get; } = hostedCapabilities;
        internal int? MaxBuiltinToolCalls { get; } = maxBuiltinToolCalls;
        internal long? ContextWindow { get; } = contextWindow;
        internal ChatClientProfileSettings? Settings { get; } = settings;
        internal MaieuticsOptions Options { get; } = options;
        internal AgentToolApprovalPolicy ToolApprovalPolicy { get; } = toolApprovalPolicy;

        public ValueTask DisposeAsync() => generationLease.DisposeAsync();
    }

    internal sealed record ModelCandidate(
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot ConfigSnapshot,
        string DefaultProfileId,
        IReadOnlyList<CandidateProfile> Profiles,
        IReadOnlyList<BoundSource> Sources,
        CapabilityRegistry CapabilityRegistry);

    internal sealed record ModelSnapshot(
        long Version,
        MaieuticsRuntimeConfiguration.ConfigurationSnapshot ConfigSnapshot,
        string DefaultProfileId,
        IReadOnlyDictionary<string, ProfileEntry> Profiles,
        IReadOnlyDictionary<string, IConfiguredChatClientSource> Sources,
        IReadOnlyList<ProfileGeneration> CreatedGenerations,
        CapabilityRegistry CapabilityRegistry);

    internal sealed record CandidateProfile(
        string Id,
        string SourceId,
        string Model,
        IConfiguredChatClientSource Source,
        ChatClientProfileSettings Settings,
        ProfileKey Key,
        long? ContextWindow);

    internal sealed record BoundSource(string Id, IConfiguredChatClientSource Source);

    internal sealed record ProfileKey(
        string ProfileId,
        string SourceId,
        string ProviderName,
        object ClientGenerationKey,
        string Model,
        ChatClientProfileSettings Settings);

    internal sealed record ProfileEntry(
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
        ModelSnapshot Snapshot,
        ProfileGeneration Generation,
        AgentModelIdentity Identity,
        AgentModelCapabilities Capabilities,
        IReadOnlyList<string> HostedCapabilities,
        int? MaxBuiltinToolCalls,
        long? ContextWindow,
        ChatClientProfileSettings? Settings = null);

    internal sealed class ProfileGeneration(IChatClient client, ILogger logger)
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

    internal sealed class ProfileGenerationLease(ProfileGeneration generation) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            return Interlocked.Exchange(ref _disposed, 1) == 0
                ? generation.ReleaseAsync()
                : ValueTask.CompletedTask;
        }
    }

    private sealed record CachedDiscovery(
        DiscoveredModelGroup Result,
        DateTime CachedAt,
        long ConfigurationVersion,
        object ClientGenerationKey,
        string? CredentialRevision);
}
