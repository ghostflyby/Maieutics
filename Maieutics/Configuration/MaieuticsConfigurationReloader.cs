using System.Threading.Channels;
using Maieutics.Plugins;
using Maieutics.Providers.ChatGpt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Maieutics.Configuration;

/// <summary>
///     Coordinates startup initialization and atomic configuration reloads across the pure
///     <see cref="MaieuticsRuntimeConfiguration" /> and <see cref="MaieuticsModelCatalog" />.
///     An invalid file, schema conflict, unknown provider field, or provider construction failure
///     rejects the reload atomically and retains the last-known-good snapshots.
/// </summary>
internal sealed class MaieuticsConfigurationReloader(
    IConfiguration configuration,
    MaieuticsConfigurationFileErrors fileErrors,
    MaieuticsRuntimeConfiguration runtimeConfiguration,
    MaieuticsModelCatalog modelCatalog,
    PluginHostManager pluginHosts,
    ILogger<MaieuticsConfigurationReloader> logger,
    ChatGptAuthService chatGptAuth,
    MaieuticsConfigurationFileProvider? files = null)
    : IAsyncDisposable
{
    private static readonly TimeSpan ReloadDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Lock _initializationGate = new();
    private readonly Channel<byte> _reloadSignals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private long _completedReloadAttempt;
    private long _completedReloadRequest;
    private long _reloadAttempt;
    private long _reloadRequest;
    private int _disposed;
    private IDisposable? _fileErrorSubscription;
    private IDisposable? _chatGptAuthSubscription;
    private IDisposable? _reloadSubscription;
    private readonly Dictionary<string, IDisposable> _permissionSubscriptions = new(StringComparer.Ordinal);
    private bool _pluginModelProvidersSubscribed;
    private Task? _initialization;
    private Task _reloadLoop = Task.CompletedTask;
    private TaskCompletionSource _reloadCompletionSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal long ReloadAttempt => Interlocked.Read(ref _reloadAttempt);
    internal long CompletedReloadAttempt => Interlocked.Read(ref _completedReloadAttempt);
    internal long ReloadRequest => Interlocked.Read(ref _reloadRequest);

    internal Task InitializeAsync(CancellationToken cancellationToken)
    {
        lock (_initializationGate)
        {
            return _initialization ??= InitializeCoreAsync(cancellationToken);
        }
    }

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
        DisposePermissionSubscriptions();
        if (_pluginModelProvidersSubscribed)
            pluginHosts.ModelProvidersChanged -= SignalReload;

        lock (_gate)
        {
            _reloadSignals.Writer.TryComplete();
        }

        await WaitForReloadDrainAsync().ConfigureAwait(false);
        await ObserveInitializationAsync().ConfigureAwait(false);
        DisposePermissionSubscriptions();

        TaskCompletionSource reloadSignal;
        lock (_gate)
        {
            reloadSignal = _reloadCompletionSignal;
        }

        reloadSignal.TrySetResult();
    }

    internal Task WaitForReloadCompletionAsync(long afterRequest, CancellationToken cancellationToken)
    {
        return WaitForReloadCompletionCoreAsync(afterRequest, cancellationToken);
    }

    internal async Task<MaieuticsConfigurationReloadInfo> ReloadNowAsync(CancellationToken cancellationToken)
    {
        if (configuration is IConfigurationRoot root) root.Reload();

        long targetRequest;
        lock (_gate)
        {
            if (_disposed != 0)
                return runtimeConfiguration.LastReload;

            targetRequest = Interlocked.Increment(ref _reloadRequest);
            _reloadSignals.Writer.TryWrite(0);
        }

        await WaitForReloadCompletionCoreAsync(targetRequest - 1, cancellationToken).ConfigureAwait(false);
        return runtimeConfiguration.LastReload;
    }

    internal Task WaitForVersionAsync(long version, CancellationToken cancellationToken)
    {
        return WaitForVersionCoreAsync(version, cancellationToken);
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var candidate = runtimeConfiguration.PrepareCandidate();
        var initialSnapshot = candidate.ToSnapshot(version: 1);
        await modelCatalog.InitializeAsync(initialSnapshot, cancellationToken).ConfigureAwait(false);
        runtimeConfiguration.Commit(candidate, version: 1);
        pluginHosts.RefreshPluginEnablement();
        StartReloadLoop();
    }

    private void StartReloadLoop()
    {
        lock (_initializationGate)
        {
            if (_reloadSubscription is not null) return;

            _fileErrorSubscription = fileErrors.RegisterSignal(SignalReload);
            _chatGptAuthSubscription = chatGptAuth.RegisterAccountsChanged(OnChatGptAuthChanged);
            pluginHosts.ModelProvidersChanged += SignalReload;
            _pluginModelProvidersSubscribed = true;
            _reloadSubscription = ChangeToken.OnChange(configuration.GetReloadToken, SignalReload);
            WatchPermissions();
            _reloadLoop = Task.Run(ProcessReloadsAsync);
            SignalReload();
        }
    }

    private void WatchPermissions()
    {
        if (files is null || Volatile.Read(ref _disposed) != 0) return;
        var directory = Path.GetDirectoryName(files.RelativePath) ?? string.Empty;
        var paths = runtimeConfiguration.PermissionFiles().Select(path => Path.Combine(directory, path))
            .ToHashSet(StringComparer.Ordinal);
        List<IDisposable>? stale = null;
        lock (_initializationGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            foreach (var path in _permissionSubscriptions.Keys.Except(paths, StringComparer.Ordinal).ToArray())
            {
                stale ??= [];
                stale.Add(_permissionSubscriptions[path]);
                _permissionSubscriptions.Remove(path);
            }
            foreach (var path in paths)
            {
                if (_permissionSubscriptions.ContainsKey(path)) continue;
                _permissionSubscriptions.Add(path, ChangeToken.OnChange(() => files.Provider.Watch(path), SignalReload));
            }
        }
        if (stale is not null)
            foreach (var registration in stale) registration.Dispose();
    }

    private void DisposePermissionSubscriptions()
    {
        IDisposable[] registrations;
        lock (_initializationGate)
        {
            if (_permissionSubscriptions.Count == 0) return;
            registrations = [.. _permissionSubscriptions.Values];
            _permissionSubscriptions.Clear();
        }
        foreach (var registration in registrations) registration.Dispose();
    }

    private void OnChatGptAuthChanged()
    {
        modelCatalog.ClearChatGptDiscoveryCache();
        SignalReload();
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
                var loadError = fileErrors.TakeLatest();
                var outcome = MaieuticsConfigurationReloadOutcome.Rejected;
                try
                {
                    outcome = await ReloadAsync().ConfigureAwait(false)
                        ? MaieuticsConfigurationReloadOutcome.Applied
                        : MaieuticsConfigurationReloadOutcome.Unchanged;
                }
                catch (Exception exception)
                {
                    WatchPermissions();
                    logger.LogError(loadError ?? exception,
                        "Rejected an invalid Maieutics configuration update. Version {ConfigurationVersion} remains active.",
                        runtimeConfiguration.Version);
                }

                TaskCompletionSource completed;
                lock (_gate)
                {
                    runtimeConfiguration.RecordReload(
                        new MaieuticsConfigurationReloadInfo(attempt, outcome, runtimeConfiguration.Version));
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

    private async Task<bool> ReloadAsync()
    {
        var configCandidate = runtimeConfiguration.PrepareCandidate();
        var currentVersion = runtimeConfiguration.Version;
        var nextVersion = checked(currentVersion + 1);
        var modelCandidate = modelCatalog.PrepareCandidate(configCandidate.ToSnapshot(nextVersion));

        if (runtimeConfiguration.HasSameConfiguration(configCandidate) &&
            modelCatalog.HasSameModelConfiguration(modelCandidate))
        {
            runtimeConfiguration.ClearCandidatePermissionDependencies();
            WatchPermissions();
            return false;
        }

        var modelReplacement = await modelCatalog
            .BuildReloadSnapshotAsync(modelCandidate, nextVersion, CancellationToken.None)
            .ConfigureAwait(false);
        string? removedOverride;
        List<string>? removedRegistered;
        var committed = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            (removedOverride, removedRegistered) = modelCatalog.CommitSnapshot(modelReplacement);
            runtimeConfiguration.Commit(configCandidate, nextVersion);
            committed = true;
        }
        catch
        {
            if (!committed)
                await MaieuticsModelCatalog.RetireSnapshotAsync(modelReplacement).ConfigureAwait(false);
            throw;
        }

        WatchPermissions();
        pluginHosts.NotifyConfigurationChanged();

        if (removedOverride is not null)
            logger.LogWarning(
                "The selected model profile {ProfileId} is no longer available; subsequent runs will use default profile {DefaultProfileId}.",
                removedOverride,
                modelReplacement.DefaultProfileId);

        foreach (var selector in removedRegistered ?? [])
            logger.LogWarning(
                "The registered automatic model profile {ProfileId} is no longer available; sessions overriding to it fall back to the process selection.",
                selector);

        logger.LogInformation("Applied Maieutics configuration version {ConfigurationVersion}.", nextVersion);
        return true;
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

    private async Task WaitForVersionCoreAsync(long version, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource signal;
            lock (_gate)
            {
                if (runtimeConfiguration.Version >= version) return;
                signal = _reloadCompletionSignal;
            }

            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    private async Task WaitForReloadDrainAsync()
    {
        if (_reloadLoop.IsCompleted) return;
        try
        {
            await _reloadLoop.WaitAsync(ReloadDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "The configuration reload loop did not drain within {TimeoutSeconds}s; disposal continues " +
                "with the remaining runtime state.",
                ReloadDrainTimeout.TotalSeconds);
        }
    }
}
