using Maieutics.Execution;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed class PluginWatcherReloadCoordinator(
    Lock gate,
    Lock lifecycleGate,
    string pluginsRoot,
    VariableTable? manifestVariables,
    TimeProvider timeProvider,
    ILogger logger,
    PluginApprovalCoordinator approvals,
    IReadOnlyList<PluginDescriptor> descriptors,
    Func<bool> registryChanged,
    Func<string, PluginDescriptor, CancellationToken, Task> reloadPlugin,
    Func<bool> stopping,
    Func<Task> stopGeneration,
    Func<Task?> startGeneration,
    string? overlayWorkspaceRoot = null,
    string? overlayWorkspacePluginsRoot = null,
    Func<CancellationToken, Task>? onGlobalApprovalsReloaded = null)
{
    private CancellationToken _generation;
    internal Task? Restart { get; private set; }

    /// <summary>Debounce window a watched plugin-file change waits before its reload starts.
    /// Internal so tests advancing a fake time provider step past exactly this window.</summary>
    internal static readonly TimeSpan PluginReloadDebounce = TimeSpan.FromMilliseconds(500);

    private FileSystemWatcher? _pluginWatcher;
    private FileSystemWatcher? _overlayPluginWatcher;
    private FileSystemWatcher? _approvalWatcher;
    private FileSystemWatcher? _workspaceApprovalWatcher;
    private CancellationTokenSource? _approvalWatcherDebounce;
    private CancellationTokenSource? _watcherDebounce;
    private readonly Dictionary<string, string> _pendingPluginChanges = new(StringComparer.Ordinal);

    private readonly List<Task> _watcherReloads = [];

    /// <summary>Internal test observability: completes when a debounced watcher reload has been
    /// applied — the same transition that finishes the reload task — so tests can await the
    /// application deterministically instead of sleeping past the debounce. A completed task is
    /// replaced on the next read, so the property is safe to await repeatedly (one await observes
    /// one applied reload). Capture it before the watched change and await it after. Await it
    /// under the caller's deadline.</summary>
    private TaskCompletionSource _reloadApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task ReloadApplied
    {
        get
        {
            lock (gate)
            {
                if (_reloadApplied.Task.IsCompleted)
                    _reloadApplied = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                return _reloadApplied.Task;
            }
        }
    }

    /// <summary>The per-event debounced wait, completed (under the gate) only after its
    /// timer is registered with the injected time provider; the completion and the
    /// property's per-read swap share the same gate, so a reader either observes the
    /// completed task or hands the completer the fresh source. Internal test observability
    /// for virtual time: advancing a fake clock past <see cref="PluginReloadDebounce"/> once
    /// this completes is guaranteed to fire the wait, so tests never sleep out the debounce
    /// in real time.</summary>
    private TaskCompletionSource _watcherDebounceRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Internal test observability: returns a task that completes when a watcher
    /// event's debounced wait has been registered with the time provider (see the field
    /// above). An already-completed registration is handed back once and a fresh source is
    /// installed in the same locked section, so a read that races the watcher chain never
    /// drops the observation: the caller sees the completed task and can advance the clock
    /// instead of waiting for a second registration that a single change never produces.</summary>
    internal Task WatcherDebounceRegistered
    {
        get
        {
            lock (gate)
            {
                Task registered = _watcherDebounceRegistered.Task;
                if (registered.IsCompleted)
                    _watcherDebounceRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return registered;
            }
        }
    }

    private HashSet<string> _localScannedRoots = [];
    private HashSet<string> _localProcessIsolatedRoots = [];
    private bool _localScannedWorkers;

    internal void SetSnapshotLock(HashSet<string> roots, HashSet<string> isolatedRoots, bool workers)
    {
        _localScannedRoots = roots;
        _localProcessIsolatedRoots = isolatedRoots;
        _localScannedWorkers = workers;
    }

    /// <summary>Watches the plugins root for manifest/permission/source changes and reloads the
    /// owning plugin's worker in-process with its latest config (the config file is re-resolved
    /// per reload, so a permission change applies without restarting the host process). Changes
    /// are debounced into one batch that reloads every changed plugin.</summary>
    internal void Start(CancellationToken generation)
    {
        // The plugins root always exists (EnsurePluginsRoot ran in Start), so the
        // watcher always runs; a plugin added later is picked up by a reload.
        var watcher = new FileSystemWatcher(pluginsRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName |
                           NotifyFilters.DirectoryName | NotifyFilters.Size
        };
        watcher.Changed += OnPluginFileChanged;
        watcher.Created += OnPluginFileChanged;
        watcher.Deleted += OnPluginFileChanged;
        watcher.Renamed += OnPluginFileChanged;
        FileSystemWatcher? overlayWatcher = null;
        FileSystemWatcher? approvalWatcher = null;
        FileSystemWatcher? workspaceApprovalWatcher = null;
        try
        {
            overlayWatcher = CreateOverlayPluginWatcher();
            // Only the root host watches the global approvals file and fans out reloads to child
            // overlays; each overlay host watches only its own workspace-scoped approvals file.
            approvalWatcher = overlayWorkspaceRoot is null
                ? CreateApprovalWatcher(approvals.ApprovalsPath)
                : null;
            workspaceApprovalWatcher = CreateApprovalWatcher(approvals.WorkspaceApprovalsPath);
            lock (gate)
            {
                generation.ThrowIfCancellationRequested();
                _generation = generation;
                _pluginWatcher = watcher;
                _overlayPluginWatcher = overlayWatcher;
                _approvalWatcher = approvalWatcher;
                _workspaceApprovalWatcher = workspaceApprovalWatcher;
                watcher.EnableRaisingEvents = true;
                if (overlayWatcher is not null) overlayWatcher.EnableRaisingEvents = true;
                if (approvalWatcher is not null) approvalWatcher.EnableRaisingEvents = true;
                if (workspaceApprovalWatcher is not null) workspaceApprovalWatcher.EnableRaisingEvents = true;
            }
        }
        catch
        {
            lock (gate)
            {
                if (_pluginWatcher == watcher) _pluginWatcher = null;
                if (_overlayPluginWatcher == overlayWatcher) _overlayPluginWatcher = null;
                if (_approvalWatcher == approvalWatcher) _approvalWatcher = null;
                if (_workspaceApprovalWatcher == workspaceApprovalWatcher) _workspaceApprovalWatcher = null;
            }
            watcher.Dispose();
            overlayWatcher?.Dispose();
            approvalWatcher?.Dispose();
            workspaceApprovalWatcher?.Dispose();
            throw;
        }
        logger.LogInformation("Watching '{PluginsRoot}' for plugin changes.", pluginsRoot);
        if (overlayWatcher is not null)
            logger.LogInformation("Watching '{PluginsRoot}' for workspace plugin changes.", overlayWorkspacePluginsRoot);
        if (approvalWatcher is not null)
            logger.LogInformation("Watching '{ApprovalsPath}' for plugin approval changes.", approvals.ApprovalsPath);
        if (workspaceApprovalWatcher is not null)
            logger.LogInformation("Watching '{ApprovalsPath}' for workspace plugin approval changes.", approvals.WorkspaceApprovalsPath);
    }

    private FileSystemWatcher? CreateOverlayPluginWatcher()
    {
        if (string.IsNullOrWhiteSpace(overlayWorkspacePluginsRoot)) return null;
        var parentDir = Path.GetDirectoryName(overlayWorkspacePluginsRoot);
        if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && WorkspacePaths.IsReparsePoint(parentDir)) ||
            !Directory.Exists(overlayWorkspacePluginsRoot) ||
            WorkspacePaths.IsReparsePoint(overlayWorkspacePluginsRoot))
            return null;

        var watcher = new FileSystemWatcher(overlayWorkspacePluginsRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName |
                           NotifyFilters.DirectoryName | NotifyFilters.Size
        };
        watcher.Changed += OnPluginFileChanged;
        watcher.Created += OnPluginFileChanged;
        watcher.Deleted += OnPluginFileChanged;
        watcher.Renamed += OnPluginFileChanged;
        return watcher;
    }

    private FileSystemWatcher? CreateApprovalWatcher(string? approvalsPath)
    {
        if (string.IsNullOrWhiteSpace(approvalsPath)) return null;
        var directory = Path.GetDirectoryName(approvalsPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return null;
        var watcher = new FileSystemWatcher(directory, Path.GetFileName(approvalsPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };
        watcher.Changed += OnApprovalFileChanged;
        watcher.Created += OnApprovalFileChanged;
        watcher.Deleted += OnApprovalFileChanged;
        watcher.Renamed += OnApprovalFileChanged;
        return watcher;
    }

    internal void OnApprovalFileChanged(object sender, FileSystemEventArgs args)
    {
        lock (gate)
        {
            if (sender is FileSystemWatcher watcher &&
                watcher != _approvalWatcher &&
                watcher != _workspaceApprovalWatcher)
                return;
            var isGlobalApprovalWatcher = sender is FileSystemWatcher source && source == _approvalWatcher;
            ScheduleLock(ref _approvalWatcherDebounce,
                async (generation, _) =>
                {
                    var changed = await approvals.ReloadApprovalFileAsync(generation).ConfigureAwait(false);
                    if (isGlobalApprovalWatcher && onGlobalApprovalsReloaded is not null)
                        await onGlobalApprovalsReloaded(generation).ConfigureAwait(false);
                    return changed;
                }, args.FullPath);
        }
    }

    internal void OnPluginFileChanged(object sender, FileSystemEventArgs args)
    {
        lock (gate)
        {
            if (sender is FileSystemWatcher watcher &&
                watcher != _pluginWatcher &&
                watcher != _overlayPluginWatcher)
                return;
            if (args is RenamedEventArgs renamed) RecordPathLock(renamed.OldFullPath);
            RecordPathLock(args.FullPath);
            ScheduleLock(ref _watcherDebounce, ReloadPluginsAsync, args.FullPath);
        }
    }

    private void RecordPathLock(string path)
    {
        if (OwnerLock(path) is { } owner) _pendingPluginChanges[owner.Id] = path;
    }

    private PluginDescriptor? OwnerLock(string path)
    {
        return descriptors.Where(descriptor => WorkspacePaths.IsSameOrInside(path, descriptor.RootDirectory))
            .MaxBy(static descriptor => descriptor.RootDirectory.Length);
    }

    private void ScheduleLock(ref CancellationTokenSource? pending,
        Func<CancellationToken, CancellationToken, Task<bool>> apply, string path)
    {
        var generation = _generation;
        if (generation.IsCancellationRequested) return;
        pending?.Cancel();
        var debounce = CancellationTokenSource.CreateLinkedTokenSource(generation);
        pending = debounce;
        _watcherReloads.RemoveAll(static task => task.IsCompleted);
        _watcherReloads.Add(Task.Run(() => ApplyAfterDebounceAsync(debounce, apply, path, generation)));
    }

    private async Task ApplyAfterDebounceAsync(CancellationTokenSource debounce,
        Func<CancellationToken, CancellationToken, Task<bool>> apply, string path, CancellationToken generation)
    {
        try
        {
            var wait = Task.Delay(PluginReloadDebounce, timeProvider, debounce.Token);
            lock (gate)
            {
                if (debounce.IsCancellationRequested || generation.IsCancellationRequested) return;
                _watcherDebounceRegistered.TrySetResult();
            }
            await wait.ConfigureAwait(false);
            debounce.Token.ThrowIfCancellationRequested();
            if (!await apply(generation, debounce.Token).ConfigureAwait(false)) return;
            lock (gate)
            {
                if (generation == _generation && !generation.IsCancellationRequested)
                    _reloadApplied.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (debounce.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Plugin reload for '{Path}' did not complete.", path);
        }
        finally
        {
            lock (gate)
            {
                if (_watcherDebounce == debounce) _watcherDebounce = null;
                if (_approvalWatcherDebounce == debounce) _approvalWatcherDebounce = null;
            }
            debounce.Dispose();
        }
    }

    private async Task<bool> ReloadPluginsAsync(CancellationToken generation, CancellationToken debounce)
    {
        var changedSet = LocalPluginSetDiffers();
        string[] changedPaths;
        lock (gate)
        {
            // A newer debounce owns the entire batch until this scan claims it.
            if (debounce.IsCancellationRequested || generation.IsCancellationRequested) return false;
            changedPaths = [.. _pendingPluginChanges.Values];
            _pendingPluginChanges.Clear();
        }
        if (changedSet)
        {
            RequestRestart(generation);
            return false;
        }

        var applied = false;
        foreach (var path in changedPaths)
        {
            generation.ThrowIfCancellationRequested();
            PluginDescriptor? owner;
            lock (gate) owner = OwnerLock(path);
            if (owner is null) continue;
            try
            {
                await reloadPlugin(path, owner, generation).ConfigureAwait(false);
                applied = true;
            }
            catch (Exception exception) when (!generation.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Plugin reload for '{Path}' did not complete.", path);
            }
        }
        return applied;
    }

    internal void Stop()
    {
        FileSystemWatcher? plugins;
        FileSystemWatcher? overlayPlugins;
        FileSystemWatcher? approvalFile;
        FileSystemWatcher? workspaceApprovalFile;
        lock (gate)
        {
            plugins = _pluginWatcher;
            overlayPlugins = _overlayPluginWatcher;
            approvalFile = _approvalWatcher;
            workspaceApprovalFile = _workspaceApprovalWatcher;
            _pluginWatcher = null;
            _overlayPluginWatcher = null;
            _approvalWatcher = null;
            _workspaceApprovalWatcher = null;
            _watcherDebounce?.Cancel();
            _approvalWatcherDebounce?.Cancel();
            _pendingPluginChanges.Clear();
        }
        plugins?.Dispose();
        overlayPlugins?.Dispose();
        approvalFile?.Dispose();
        workspaceApprovalFile?.Dispose();
    }

    internal async Task StopAsync(CancellationToken shutdownBudget)
    {
        Stop();
        Task[] reloading;
        lock (gate)
        {
            reloading = [.. _watcherReloads];
            _watcherReloads.Clear();
        }
        try
        {
            await Task.WhenAll(reloading).WaitAsync(shutdownBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownBudget.IsCancellationRequested)
        {
            logger.LogWarning("Plugin watcher reloads exceeded the host shutdown budget.");
        }
    }

    /// <summary>Detects project membership, registry input and worker host transitions
    /// using only local manifests and lock metadata.</summary>
    internal bool LocalPluginSetDiffers()
    {
        if (registryChanged()) return true;
        var scannedRoots = ScanLocalPluginRoots(out var scannedWorkers, out var scannedProcessIsolated);
        HashSet<string> current;
        HashSet<string> previousProcessIsolated;
        bool localWorkers;
        lock (gate)
        {
            localWorkers = _localScannedWorkers;
            current = _localScannedRoots;
            previousProcessIsolated = _localProcessIsolatedRoots;
        }

        // Comparing against the scanned local baseline keeps excluded roots (process isolation,
        // dependency cycles, or import conflicts) from looping restarts; a previously
        // process-isolated root that becomes in-process-loadable still triggers a restart.
        return localWorkers != scannedWorkers ||
               !current.SetEquals(scannedRoots) ||
               previousProcessIsolated.Any(root => scannedRoots.Contains(root) && !scannedProcessIsolated.Contains(root));
    }

    /// <summary>Import-target directories outside the plugins root, warned about once per
    /// manager lifetime. They are excluded from the plugin-set difference — the loaded
    /// descriptor set is root-contained by definition, so counting them would make the
    /// difference permanently true and escalate every watched change (pure content edits
    /// included) into a generation restart that re-detects itself.</summary>
    private readonly HashSet<string> _warnedOutOfRootImportTargets = new(StringComparer.Ordinal);

    /// <summary>Scans the local plugin set without touching the Deno toolchain: the root
    /// project plus every local file-import target whose directory carries a loadable
    /// maieutics.json. Roots are normalized full paths; targets resolving outside the
    /// plugins root are skipped with a one-time warning — the watcher cannot see them and
    /// the loaded set never contains them, so they are inert for set management.</summary>
    internal HashSet<string> ScanLocalPluginRoots(
        out bool workers,
        out HashSet<string> processIsolatedRoots)
    {
        var roots = new HashSet<string>(WorkspacePaths.PathComparer);
        processIsolatedRoots = new HashSet<string>(WorkspacePaths.PathComparer);
        workers = false;
        ScanPluginTree(pluginsRoot, manifestVariables, roots, processIsolatedRoots, ref workers, rejectReparsePoints: false);

        if (!string.IsNullOrWhiteSpace(overlayWorkspaceRoot) &&
            !string.IsNullOrWhiteSpace(overlayWorkspacePluginsRoot))
        {
            var parentDir = Path.GetDirectoryName(overlayWorkspacePluginsRoot);
            if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && WorkspacePaths.IsReparsePoint(parentDir)) ||
                !Directory.Exists(overlayWorkspacePluginsRoot) ||
                WorkspacePaths.IsReparsePoint(overlayWorkspacePluginsRoot))
                return roots;

            var workspaceVariables = manifestVariables?.WithWorkspace(overlayWorkspaceRoot);
            ScanPluginTree(overlayWorkspacePluginsRoot, workspaceVariables, roots, processIsolatedRoots, ref workers, rejectReparsePoints: true);
        }

        return roots;
    }

    private void ScanPluginTree(
        string treeRoot,
        VariableTable? effectiveVariables,
        HashSet<string> roots,
        HashSet<string> processIsolatedRoots,
        ref bool workers,
        bool rejectReparsePoints)
    {
        Action<string>? onOutOfRoot = rejectReparsePoints ? null : WarnOutOfRootImportTargetOnce;
        foreach (var directory in PluginDiscovery.EnumeratePluginTreeDirectories(treeRoot, rejectReparsePoints, onOutOfRoot))
        {
            if (!PluginManifest.TryLoad(directory, effectiveVariables, out var descriptor, out _)) continue;
            roots.Add(directory);
            workers |= descriptor.Workers.Count > 0;
            if (PluginHostManager.RequiresProcessIsolation(descriptor)) processIsolatedRoots.Add(directory);
        }
    }

    private void WarnOutOfRootImportTargetOnce(string normalizedDirectory)
    {
        lock (gate)
        {
            if (!_warnedOutOfRootImportTargets.Add(normalizedDirectory)) return;
        }

        logger.LogWarning(
            "The local import target '{Directory}' resolves outside the plugins root '{PluginsRoot}'; " +
            "it is excluded from the plugin set (its changes cannot trigger reloads or restarts). " +
            "Move the dependency at/under the plugins root to manage it as a plugin.",
            normalizedDirectory,
            pluginsRoot);
    }

    private bool _restartRequested;
    private TaskCompletionSource? _restartApplied;

    internal void RequestRestart(CancellationToken? generation = null)
    {
        lock (lifecycleGate)
        {
            if (stopping()) return;
            if (generation is { } source)
            {
                lock (gate)
                {
                    if (source != _generation || source.IsCancellationRequested) return;
                    _restartApplied = _reloadApplied;
                }
            }
            if (Restart is null) Restart = RestartCoreAsync();
            else _restartRequested = true;
        }
    }

    private async Task RestartCoreAsync()
    {
        // The requesting reload is part of the generation that shutdown joins.
        await Task.Yield();
        try
        {
            while (true)
            {
                await stopGeneration().ConfigureAwait(false);
                Task? startup;
                lock (lifecycleGate)
                {
                    _restartRequested = false;
                    startup = startGeneration();
                    if (startup is null)
                    {
                        _restartApplied = null;
                        Restart = null;
                        return;
                    }
                }
                await startup.ConfigureAwait(false);

                // Changes made between watcher disposal and re-arming have no event.
                var changed = LocalPluginSetDiffers();
                lock (lifecycleGate)
                {
                    if (stopping() || (!changed && !_restartRequested))
                    {
                        lock (gate)
                        {
                            if (!stopping() && !_generation.IsCancellationRequested) _restartApplied?.TrySetResult();
                            _restartApplied = null;
                        }
                        Restart = null;
                        return;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The plugin host restart did not complete.");
            lock (lifecycleGate)
            {
                _restartApplied = null;
                Restart = null;
            }
        }
    }
}
