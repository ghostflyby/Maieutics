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
    Func<IReadOnlyList<(string WorkspaceRoot, string PluginsRoot)>>? workspacePluginRootsAccessor = null)
{
    private CancellationToken _generation;
    internal Task? Restart { get; private set; }

    /// <summary>Debounce window a watched plugin-file change waits before its reload starts.
    /// Internal so tests advancing a fake time provider step past exactly this window.</summary>
    internal static readonly TimeSpan PluginReloadDebounce = TimeSpan.FromMilliseconds(500);

    private FileSystemWatcher? _pluginWatcher;
    private FileSystemWatcher? _approvalWatcher;
    private readonly Dictionary<string, FileSystemWatcher> _workspacePluginWatchers =
        new(WorkspacePaths.PathComparer);
    private readonly Dictionary<string, FileSystemWatcher> _workspacePluginsParentWatchers =
        new(WorkspacePaths.PathComparer);
    private bool _workspaceRefreshRunning;
    private bool _workspaceRefreshPending;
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
        FileSystemWatcher? approvalWatcher = null;
        try
        {
            approvalWatcher = CreateApprovalWatcher();
            lock (gate)
            {
                generation.ThrowIfCancellationRequested();
                _generation = generation;
                _pluginWatcher = watcher;
                _approvalWatcher = approvalWatcher;
                watcher.EnableRaisingEvents = true;
                if (approvalWatcher is not null) approvalWatcher.EnableRaisingEvents = true;
            }
        }
        catch
        {
            lock (gate)
            {
                if (_pluginWatcher == watcher) _pluginWatcher = null;
                if (_approvalWatcher == approvalWatcher) _approvalWatcher = null;
            }
            watcher.Dispose();
            approvalWatcher?.Dispose();
            throw;
        }
        SyncWorkspacePluginWatchers();
        logger.LogInformation("Watching '{PluginsRoot}' for plugin changes.", pluginsRoot);
        if (approvalWatcher is not null)
            logger.LogInformation("Watching '{ApprovalsPath}' for plugin approval changes.", approvals.ApprovalsPath);
    }

    private FileSystemWatcher? CreateApprovalWatcher()
    {
        var directory = Path.GetDirectoryName(approvals.ApprovalsPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return null;
        var watcher = new FileSystemWatcher(directory, Path.GetFileName(approvals.ApprovalsPath))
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
            if (sender is FileSystemWatcher && sender != _approvalWatcher) return;
            ScheduleLock(ref _approvalWatcherDebounce,
                (generation, _) => approvals.ReloadApprovalFileAsync(generation), args.FullPath);
        }
    }

    internal void OnPluginFileChanged(object sender, FileSystemEventArgs args)
    {
        lock (gate)
        {
            if (sender is FileSystemWatcher watcher &&
                watcher != _pluginWatcher &&
                !_workspacePluginWatchers.ContainsValue(watcher))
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
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return descriptors.Where(descriptor => IsWithin(path, descriptor.RootDirectory, comparison))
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
        FileSystemWatcher? approvalFile;
        FileSystemWatcher[] workspaceWatchers;
        FileSystemWatcher[] parentWatchers;
        lock (gate)
        {
            plugins = _pluginWatcher;
            approvalFile = _approvalWatcher;
            _pluginWatcher = null;
            _approvalWatcher = null;
            workspaceWatchers = [.. _workspacePluginWatchers.Values];
            _workspacePluginWatchers.Clear();
            parentWatchers = [.. _workspacePluginsParentWatchers.Values];
            _workspacePluginsParentWatchers.Clear();
            _workspaceRefreshPending = false;
            _watcherDebounce?.Cancel();
            _approvalWatcherDebounce?.Cancel();
            _pendingPluginChanges.Clear();
        }
        plugins?.Dispose();
        approvalFile?.Dispose();
        foreach (var watcher in workspaceWatchers) watcher.Dispose();
        foreach (var watcher in parentWatchers) watcher.Dispose();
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
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var comparer = StringComparer.FromComparison(comparison);
        var roots = new HashSet<string>(comparer);
        processIsolatedRoots = new HashSet<string>(comparer);
        workers = false;
        ScanPluginTree(pluginsRoot, manifestVariables, roots, processIsolatedRoots, ref workers, comparison, rejectReparsePoints: false);

        if (workspacePluginRootsAccessor is not null)
        {
            foreach (var (rawWorkspaceRoot, rawPluginsDir) in workspacePluginRootsAccessor())
            {
                if (string.IsNullOrWhiteSpace(rawWorkspaceRoot) ||
                    string.IsNullOrWhiteSpace(rawPluginsDir) ||
                    !Directory.Exists(rawPluginsDir))
                    continue;
                var parentDir = Path.GetDirectoryName(rawPluginsDir);
                if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && IsReparsePoint(parentDir)) ||
                    IsReparsePoint(rawPluginsDir))
                    continue;
                var workspaceVariables = manifestVariables?.WithWorkspace(rawWorkspaceRoot);
                ScanPluginTree(rawPluginsDir, workspaceVariables, roots, processIsolatedRoots, ref workers, comparison, rejectReparsePoints: true);
            }
        }

        return roots;
    }

    private void ScanPluginTree(
        string treeRoot,
        VariableTable? effectiveVariables,
        HashSet<string> roots,
        HashSet<string> processIsolatedRoots,
        ref bool workers,
        StringComparison comparison,
        bool rejectReparsePoints)
    {
        var normalizedTreeRoot = NormalizeRoot(treeRoot);
        if (PluginManifest.TryLoad(normalizedTreeRoot, effectiveVariables, out var project, out _))
        {
            roots.Add(normalizedTreeRoot);
            workers |= project.Workers.Count > 0;
            if (PluginHostManager.RequiresProcessIsolation(project)) processIsolatedRoots.Add(normalizedTreeRoot);
        }

        foreach (var importTarget in PluginManifest.ReadLocalImportTargets(normalizedTreeRoot))
        {
            var packageDirectory = Path.GetDirectoryName(importTarget);
            if (packageDirectory is null || !Directory.Exists(packageDirectory)) continue;
            if (rejectReparsePoints && IsReparsePoint(packageDirectory)) continue;

            var normalized = NormalizeRoot(packageDirectory);
            if (!IsWithin(normalized, normalizedTreeRoot, comparison))
            {
                if (!rejectReparsePoints) WarnOutOfRootImportTargetOnce(normalized);
                continue;
            }

            if (!PluginManifest.TryLoad(normalized, effectiveVariables, out var package, out _)) continue;
            workers |= package.Workers.Count > 0;
            roots.Add(normalized);
            if (PluginHostManager.RequiresProcessIsolation(package)) processIsolatedRoots.Add(normalized);
        }
    }

    private static bool IsReparsePoint(string path) => WorkspacePaths.IsReparsePoint(path);

    private void SyncWorkspacePluginWatchers()
    {
        if (workspacePluginRootsAccessor is null) return;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var comparer = StringComparer.FromComparison(comparison);
        var desired = new HashSet<string>(comparer);
        var desiredParents = new Dictionary<string, string>(comparer);
        foreach (var (_, rawPluginsDir) in workspacePluginRootsAccessor())
        {
            if (string.IsNullOrWhiteSpace(rawPluginsDir)) continue;
            var parentDir = Path.GetDirectoryName(rawPluginsDir);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && IsReparsePoint(parentDir))
                continue;
            if (Directory.Exists(rawPluginsDir))
            {
                if (!IsReparsePoint(rawPluginsDir)) desired.Add(NormalizeRoot(rawPluginsDir));
                continue;
            }

            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                var leaf = Path.GetFileName(rawPluginsDir);
                if (!string.IsNullOrWhiteSpace(leaf))
                    desiredParents[NormalizeRoot(parentDir)] = leaf;
            }
        }

        var toDispose = new List<FileSystemWatcher>();
        var toCreate = new List<string>();
        var toCreateParents = new List<(string ParentDir, string Leaf)>();
        lock (gate)
        {
            if (_pluginWatcher is null || _generation.IsCancellationRequested) return;
            foreach (var (root, existing) in _workspacePluginWatchers.ToArray())
            {
                if (!desired.Contains(root))
                {
                    _workspacePluginWatchers.Remove(root);
                    toDispose.Add(existing);
                }
            }

            foreach (var root in desired)
            {
                if (!_workspacePluginWatchers.ContainsKey(root))
                    toCreate.Add(root);
            }

            foreach (var (parentDir, existing) in _workspacePluginsParentWatchers.ToArray())
            {
                if (!desiredParents.ContainsKey(parentDir))
                {
                    _workspacePluginsParentWatchers.Remove(parentDir);
                    toDispose.Add(existing);
                }
            }

            foreach (var (parentDir, leaf) in desiredParents)
            {
                if (!_workspacePluginsParentWatchers.ContainsKey(parentDir))
                    toCreateParents.Add((parentDir, leaf));
            }
        }

        foreach (var stale in toDispose) stale.Dispose();

        foreach (var root in toCreate)
        {
            FileSystemWatcher? created = null;
            try
            {
                created = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName |
                                   NotifyFilters.DirectoryName | NotifyFilters.Size
                };
                created.Changed += OnPluginFileChanged;
                created.Created += OnPluginFileChanged;
                created.Deleted += OnPluginFileChanged;
                created.Renamed += OnPluginFileChanged;
                bool installed;
                lock (gate)
                {
                    installed = _pluginWatcher is not null &&
                                !_generation.IsCancellationRequested &&
                                _workspacePluginWatchers.TryAdd(root, created);
                    if (installed) created.EnableRaisingEvents = true;
                }
                if (!installed) created.Dispose();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                created?.Dispose();
                logger.LogWarning(exception, "Could not watch workspace plugins directory '{PluginsRoot}'.", root);
            }
        }

        foreach (var (parentDir, leaf) in toCreateParents)
        {
            FileSystemWatcher? created = null;
            try
            {
                created = new FileSystemWatcher(parentDir, leaf)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.DirectoryName
                };
                created.Created += OnWorkspacePluginsDirectoryChanged;
                created.Renamed += OnWorkspacePluginsDirectoryChanged;
                bool installed;
                lock (gate)
                {
                    installed = _pluginWatcher is not null &&
                                !_generation.IsCancellationRequested &&
                                _workspacePluginsParentWatchers.TryAdd(parentDir, created);
                    if (installed) created.EnableRaisingEvents = true;
                }
                if (!installed) created.Dispose();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                created?.Dispose();
                logger.LogWarning(exception, "Could not watch workspace state directory '{ParentDir}'.", parentDir);
            }
        }
    }

    private void OnWorkspacePluginsDirectoryChanged(object sender, FileSystemEventArgs args)
    {
        RequestWorkspacePluginRefresh();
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

    private static string NormalizeRoot(string directory)
    {
        return Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsWithin(string path, string root, StringComparison comparison)
    {
        if (path.Equals(root, comparison)) return true;
        return path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private bool _restartRequested;
    private TaskCompletionSource? _restartApplied;

    internal void RequestWorkspacePluginRefresh()
    {
        if (workspacePluginRootsAccessor is null) return;
        lock (gate)
        {
            if (_pluginWatcher is null || _generation.IsCancellationRequested) return;
            _workspaceRefreshPending = true;
            if (_workspaceRefreshRunning) return;
            _workspaceRefreshRunning = true;
            var generation = _generation;
            _watcherReloads.RemoveAll(static task => task.IsCompleted);
            _watcherReloads.Add(Task.Run(() => RunWorkspacePluginRefreshAsync(generation)));
        }
    }

    private Task RunWorkspacePluginRefreshAsync(CancellationToken generation)
    {
        try
        {
            while (true)
            {
                lock (gate)
                {
                    if (!_workspaceRefreshPending || generation.IsCancellationRequested || _generation != generation)
                    {
                        _workspaceRefreshRunning = false;
                        return Task.CompletedTask;
                    }
                    _workspaceRefreshPending = false;
                }

                SyncWorkspacePluginWatchers();
                if (LocalPluginSetDiffers())
                {
                    lock (gate)
                    {
                        _workspaceRefreshPending = false;
                        _workspaceRefreshRunning = false;
                    }
                    RequestRestart(generation);
                    return Task.CompletedTask;
                }
            }
        }
        catch (Exception exception) when (!generation.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Workspace plugin refresh did not complete.");
            lock (gate) _workspaceRefreshRunning = false;
            return Task.CompletedTask;
        }
    }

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
