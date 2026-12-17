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
    Func<Task?> startGeneration)
{
    private CancellationToken _generation;
    internal Task? Restart { get; private set; }

    /// <summary>Debounce window a watched plugin-file change waits before its reload starts.
    /// Internal so tests advancing a fake time provider step past exactly this window.</summary>
    internal static readonly TimeSpan PluginReloadDebounce = TimeSpan.FromMilliseconds(500);

    private FileSystemWatcher? _pluginWatcher;
    private FileSystemWatcher? _approvalWatcher;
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
        _generation = generation;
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
        _pluginWatcher = watcher;
        watcher.EnableRaisingEvents = true;
        logger.LogInformation("Watching '{PluginsRoot}' for plugin changes.", pluginsRoot);
        StartApprovalWatcher();
    }

    /// <summary>Watches the persisted approval registry so an external edit (a user or tool
    /// changing <c>plugin-approvals.json</c> while the process runs) applies without a restart.
    /// The file is our own atomic-write target too, so an observed event is reloaded and
    /// recomputed; an identical rewrite produces no approval transitions.</summary>
    private void StartApprovalWatcher()
    {
        var directory = Path.GetDirectoryName(approvals.ApprovalsPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        var watcher = new FileSystemWatcher(directory, Path.GetFileName(approvals.ApprovalsPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };
        watcher.Changed += OnApprovalFileChanged;
        watcher.Created += OnApprovalFileChanged;
        watcher.Deleted += OnApprovalFileChanged;
        watcher.Renamed += OnApprovalFileChanged;
        _approvalWatcher = watcher;
        watcher.EnableRaisingEvents = true;
        logger.LogInformation("Watching '{ApprovalsPath}' for plugin approval changes.", approvals.ApprovalsPath);
    }

    internal void OnApprovalFileChanged(object sender, FileSystemEventArgs args)
    {
        lock (gate)
        {
            if (sender is FileSystemWatcher && sender != _approvalWatcher) return;
            ScheduleLock(ref _approvalWatcherDebounce, approvals.ReloadApprovalFileAsync, args.FullPath);
        }
    }

    internal void OnPluginFileChanged(object sender, FileSystemEventArgs args)
    {
        lock (gate)
        {
            if (sender is FileSystemWatcher && sender != _pluginWatcher) return;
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

    private void ScheduleLock(ref CancellationTokenSource? pending, Func<CancellationToken, Task> apply, string path)
    {
        if (_generation.IsCancellationRequested) return;
        pending?.Cancel();
        pending = CancellationTokenSource.CreateLinkedTokenSource(_generation);
        _watcherReloads.RemoveAll(static task => task.IsCompleted);
        _watcherReloads.Add(ApplyAfterDebounceAsync(pending, apply, path, _generation));
    }

    private async Task ApplyAfterDebounceAsync(CancellationTokenSource debounce,
        Func<CancellationToken, Task> apply, string path, CancellationToken generation)
    {
        try
        {
            var wait = Task.Delay(PluginReloadDebounce, timeProvider, debounce.Token);
            _watcherDebounceRegistered.TrySetResult();
            await wait.ConfigureAwait(false);
            lock (gate)
            {
                if (debounce.IsCancellationRequested) return;
                // Once admitted, a reload belongs to the generation. Later file events
                // may replace the next debounce, but cannot interrupt this publication.
                if (_watcherDebounce == debounce) _watcherDebounce = null;
                if (_approvalWatcherDebounce == debounce) _approvalWatcherDebounce = null;
            }
            await apply(generation).ConfigureAwait(false);
            lock (gate) _reloadApplied.TrySetResult();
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

    private async Task ReloadPluginsAsync(CancellationToken generation)
    {
        if (LocalPluginSetDiffers())
        {
            RequestRestart();
            return;
        }

        string[] changedPaths;
        lock (gate)
        {
            if (_watcherDebounce is not null || generation.IsCancellationRequested) return;
            changedPaths = [.. _pendingPluginChanges.Values];
            _pendingPluginChanges.Clear();
        }

        foreach (var path in changedPaths)
        {
            generation.ThrowIfCancellationRequested();
            PluginDescriptor? owner;
            lock (gate) owner = OwnerLock(path);
            if (owner is null) continue;
            try
            {
                await reloadPlugin(path, owner, generation).ConfigureAwait(false);
            }
            catch (Exception exception) when (!generation.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Plugin reload for '{Path}' did not complete.", path);
            }
        }
    }

    internal void Stop()
    {
        FileSystemWatcher? plugins;
        FileSystemWatcher? approvalFile;
        lock (gate)
        {
            plugins = _pluginWatcher;
            approvalFile = _approvalWatcher;
            _pluginWatcher = null;
            _approvalWatcher = null;
            _watcherDebounce?.Cancel();
            _approvalWatcherDebounce?.Cancel();
            _pendingPluginChanges.Clear();
        }
        plugins?.Dispose();
        approvalFile?.Dispose();
    }

    internal async Task StopAsync()
    {
        Stop();
        Task[] reloading;
        lock (gate)
        {
            reloading = [.. _watcherReloads];
            _watcherReloads.Clear();
        }
        await Task.WhenAll(reloading).ConfigureAwait(false);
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
        if (PluginManifest.TryLoad(pluginsRoot, manifestVariables, out var project, out _))
        {
            var normalizedRoot = NormalizeRoot(pluginsRoot);
            roots.Add(normalizedRoot);
            workers = project.Workers.Count > 0;
            if (PluginHostManager.RequiresProcessIsolation(project)) processIsolatedRoots.Add(normalizedRoot);
        }

        foreach (var importTarget in PluginManifest.ReadLocalImportTargets(pluginsRoot))
        {
            var packageDirectory = Path.GetDirectoryName(importTarget);
            if (packageDirectory is null ||
                !Directory.Exists(packageDirectory) ||
                !PluginManifest.TryLoad(packageDirectory, manifestVariables, out var package, out _))
                continue;

            var normalized = NormalizeRoot(packageDirectory);
            if (!IsWithin(normalized, pluginsRoot, comparison))
            {
                WarnOutOfRootImportTargetOnce(normalized);
                continue;
            }

            workers |= package.Workers.Count > 0;
            roots.Add(normalized);
            if (PluginHostManager.RequiresProcessIsolation(package)) processIsolatedRoots.Add(normalized);
        }

        return roots;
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

    internal void RequestRestart()
    {
        lock (lifecycleGate)
        {
            if (stopping()) return;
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
                        Restart = null;
                        return;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The plugin host restart did not complete.");
            lock (lifecycleGate) Restart = null;
        }
    }
}
