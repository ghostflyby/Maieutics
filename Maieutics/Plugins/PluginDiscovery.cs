using Maieutics.Execution;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed class PluginDiscovery(
    string pluginsRoot,
    string executable,
    PluginHostModule modules,
    bool includeBuiltInPlugins,
    VariableTable? manifestVariables,
    ILogger logger,
    Func<IReadOnlyList<(string WorkspaceRoot, string PluginsRoot)>>? workspacePluginRootsAccessor = null)
{
    /// <summary>The plugin set discovery resolved, ready to publish. Discovery shells out to
    /// the Deno toolchain and the npm/jsr registries, so it is deliberately separate from
    /// host startup: it runs outside both the lifecycle gate and the state gate, and
    /// only its result is published under them.</summary>
    internal readonly record struct PluginStartupPlan(
        IReadOnlyList<PluginDescriptor> Enabled,
        PluginImportMergeResult ImportMerge,
        HashSet<string> LocalRoots,
        HashSet<string> LocalProcessIsolatedRoots,
        bool LocalWorkers);

    /// <summary>Resolves the plugin set from the plugins root. Waits on child processes for up
    /// to a minute per registry entry, and touches none of the gated state, so callers must run
    /// it before taking <c>lifecycleGate</c> or <c>gate</c>: holding either across the scan
    /// stalls every control-plane reader — status, registrations, and each control-bus frame —
    /// and spends a thread-pool thread on blocking waits inside async startup.</summary>
    internal async Task<PluginStartupPlan> DiscoverPluginsAsync(PluginWatcherReloadCoordinator watcher,
        CancellationToken cancellationToken)
    {
        EnsurePluginsRoot();
        var localRoots = watcher.ScanLocalPluginRoots(out var localWorkers, out var localProcessIsolatedRoots);
        var builtIn = ScanBuiltInPlugins();
        var scanned = new List<PluginDescriptor>(builtIn);
        scanned.AddRange(await ScanPluginsAsync(cancellationToken).ConfigureAwait(false));
        scanned.AddRange(ScanWorkspacePlugins());
        var graph = PluginDependencyGraph.Validate(scanned);
        foreach (var exclusion in graph.Exclusions)
        {
            logger.LogWarning(
                "Plugin '{PluginId}' is excluded: {Reason} — {Detail}.",
                exclusion.PluginId,
                exclusion.Reason,
                exclusion.Detail);
        }

        var importMerge = PluginImportMerger.Merge(graph.Enabled, PluginHostModule.ReservedImportKeys);
        foreach (var warning in importMerge.Warnings)
        {
            logger.LogWarning("Plugin import merge: {Warning}.", warning);
        }

        foreach (var exclusion in importMerge.Exclusions)
        {
            logger.LogWarning(
                "Plugin '{PluginId}' is excluded: {Reason} — {Detail}.",
                exclusion.PluginId,
                exclusion.Reason,
                exclusion.Detail);
        }

        var enabled = graph.Enabled
            .Where(plugin => !importMerge.ExcludedPluginIds.Contains(plugin.Id))
            .ToArray();
        return new PluginStartupPlan(
            enabled,
            importMerge,
            localRoots,
            localProcessIsolatedRoots,
            localWorkers);
    }

    /// <summary>Creates the plugins root on first start as an empty deno project skeleton:
    /// a <c>deno.json</c> (package identity + SDK import mapping) and a <c>maieutics.json</c>
    /// with no entrypoints. The directory is idempotent — an existing user project is never
    /// overwritten.</summary>
    private void EnsurePluginsRoot()
    {
        if (Directory.Exists(pluginsRoot)) return;

        Directory.CreateDirectory(pluginsRoot);
        var denoJson = Path.Combine(pluginsRoot, "deno.json");
        if (!File.Exists(denoJson))
            File.WriteAllText(
                denoJson,
                """
                {
                  "name": "@maieutics/plugins",
                  "version": "0.1.0",
                  "imports": {
                    "@maieutics/plugin-sdk": "jsr:@maieutics/plugin-sdk@^0.3"
                  }
                }
                """);
        var manifestPath = Path.Combine(pluginsRoot, "maieutics.json");
        if (!File.Exists(manifestPath))
            File.WriteAllText(
                manifestPath,
                """
                {
                  "isolation": "auto",
                  "entrypoints": {}
                }
                """);
        logger.LogInformation(
            "Created the plugin directory '{PluginsRoot}' with an empty deno project skeleton.",
            pluginsRoot);
    }

    internal bool RegistryChanged() =>
        !_registryInputs.SequenceEqual(RegistryImports()) ||
        (_registryInputs.Length > 0 && _registryLock != File.GetLastWriteTimeUtc(Path.Combine(pluginsRoot, "deno.lock")));

    private readonly PluginRegistryResolver _registryResolver = new();
    private PluginImportEntry[] _registryInputs = [];
    private DateTime _registryLock;

    private PluginImportEntry[] RegistryImports() => PluginManifest.ReadImports(pluginsRoot)
        .Where(entry => entry.Value.StartsWith("jsr:", StringComparison.Ordinal) ||
                        entry.Value.StartsWith("npm:", StringComparison.Ordinal))
        .ToArray();

    private async Task<List<PluginDescriptor>> ScanPluginsAsync(CancellationToken cancellationToken)
    {
        // The plugins root always exists (EnsurePluginsRoot ran in Start): it is
        // itself the plugin project. Its maieutics.json declares its own
        // entrypoints (empty in the skeleton), and its deno.json imports declare
        // the installed plugins (local file/workspace packages whose directory
        // carries a maieutics.json). jsr:/npm: imports are resolved by the Deno
        // toolchain at install time, not by the kernel.
        var result = new List<PluginDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddDescriptor(PluginDescriptor descriptor)
        {
            if (seen.Add(descriptor.Id))
            {
                result.Add(descriptor);
                logger.LogInformation(
                    "Discovered Maieutics plugin '{PluginName}' with {WorkerCount} worker entrypoint(s).",
                    descriptor.Name,
                    descriptor.Workers.Count);
            }
        }

        foreach (var descriptor in ScanProject(pluginsRoot))
        {
            AddDescriptor(descriptor);
        }

        _registryLock = File.GetLastWriteTimeUtc(Path.Combine(pluginsRoot, "deno.lock"));
        var inputs = RegistryImports();
        var resolved = await _registryResolver.ResolveAsync(inputs, executable,
            pluginsRoot, cancellationToken).ConfigureAwait(false);
        _registryInputs = inputs;
        foreach (var entry in resolved)
        {
            if (entry.Descriptor is not null) AddDescriptor(entry.Descriptor);
            foreach (var diagnostic in entry.Diagnostics)
                logger.LogWarning("{Diagnostic}.", LogText.Escape(diagnostic));
        }
        return result;
    }

    /// <summary>Discovers the embedded built-in plugin packages materialized by
    /// <see cref="PluginHostModule" />. They join discovery before user plugins under the
    /// reserved <c>builtin:</c> id namespace; manifests cannot opt into that identity.</summary>
    private List<PluginDescriptor> ScanBuiltInPlugins()
    {
        var result = new List<PluginDescriptor>();
        if (!includeBuiltInPlugins) return result;
        var directory = modules.BuiltinPluginsDirectory;
        if (!Directory.Exists(directory)) return result;

        foreach (var pluginDirectory in Directory.EnumerateDirectories(directory)
                     .OrderBy(static path => Path.GetFileName(path), StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(pluginDirectory, "maieutics.json"))) continue;
            if (!PluginManifest.TryLoadBuiltIn(pluginDirectory, out var descriptor, out var error))
            {
                logger.LogWarning(
                    "Built-in plugin directory '{Directory}' failed to load and is skipped ({Failure}).",
                    pluginDirectory,
                    error);
                continue;
            }

            result.Add(descriptor);
            logger.LogInformation(
                "Discovered built-in Maieutics plugin '{PluginId}' with {WorkerCount} worker entrypoint(s).",
                descriptor.Id,
                descriptor.Workers.Count);
        }

        return result;
    }

    /// <summary>Scans one plugin project directory: itself, plus its imports-declared local plugins.</summary>
    private List<PluginDescriptor> ScanProject(string projectDirectory)
    {
        var result = new List<PluginDescriptor>();
        AddScannedDescriptor(result, projectDirectory);

        foreach (var importTarget in PluginManifest.ReadLocalImportTargets(projectDirectory))
        {
            var packageDirectory = Path.GetDirectoryName(importTarget);
            if (packageDirectory is null || !Directory.Exists(packageDirectory)) continue;
            AddScannedDescriptor(result, packageDirectory);
        }
        return result;
    }

    /// <summary>Adds one scanned plugin directory when it loads and does not require
    /// process isolation. A directory that carries declarations (maieutics.json or an
    /// mcp.json data file) but fails to load is an authoring error, so it degrades
    /// visibly instead of silently disappearing from the plugin set.</summary>
    private void AddScannedDescriptor(List<PluginDescriptor> result, string directory)
    {
        if (!PluginManifest.TryLoad(directory, manifestVariables, out var descriptor, out var error))
        {
            if (File.Exists(Path.Combine(directory, "maieutics.json")) ||
                File.Exists(Path.Combine(directory, "mcp.json")))
                logger.LogWarning(
                    "Plugin directory '{Directory}' failed to load and is skipped ({Failure}).",
                    directory,
                    error);
            return;
        }

        if (!PluginHostManager.RequiresProcessIsolation(descriptor)) result.Add(descriptor);
    }

    /// <summary>Discovers workspace-layer plugins from each known workspace's authoritative
    /// plugins root (<c>.maieutics/plugins</c> for managed workspaces, <c>.external-state/&lt;hash&gt;/plugins</c>
    /// for external manual workspaces). Reparse points and import targets escaping the plugins
    /// root are rejected; every discovered plugin receives a deterministic workspace-scoped id
    /// so workspaces cannot collide or shadow built-in/user plugins.</summary>
    private List<PluginDescriptor> ScanWorkspacePlugins()
    {
        var result = new List<PluginDescriptor>();
        if (workspacePluginRootsAccessor is null) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (workspaceRoot, workspacePluginsRoot) in EnumerateValidWorkspacePluginRoots(workspacePluginRootsAccessor))
        {
            var workspaceVariables = manifestVariables?.WithWorkspace(workspaceRoot);
            foreach (var candidateDir in EnumeratePluginTreeDirectories(workspacePluginsRoot, rejectReparsePoints: true))
            {
                if (!PluginManifest.TryLoad(candidateDir, workspaceVariables, out var descriptor, out var error))
                {
                    if (File.Exists(Path.Combine(candidateDir, "maieutics.json")) ||
                        File.Exists(Path.Combine(candidateDir, "mcp.json")))
                        logger.LogWarning(
                            "Workspace plugin directory '{Directory}' failed to load and is skipped ({Failure}).",
                            candidateDir,
                            error);
                    continue;
                }

                if (PluginHostManager.RequiresProcessIsolation(descriptor)) continue;

                var scopedId = BuildWorkspacePluginId(workspaceRoot, descriptor.Id);
                if (!seen.Add(scopedId)) continue;
                var scoped = descriptor with
                {
                    Id = scopedId,
                    Scope = PluginScope.Workspace,
                    WorkspaceRoot = workspaceRoot
                };
                result.Add(scoped);
                logger.LogInformation(
                    "Discovered workspace plugin '{PluginId}' for workspace '{WorkspaceRoot}' with {WorkerCount} worker entrypoint(s).",
                    scoped.Id,
                    workspaceRoot,
                    scoped.Workers.Count);
            }
        }

        return result;
    }

    internal static string BuildWorkspacePluginId(string workspaceRoot, string rawPluginId)
    {
        var rootKey = WorkspacePaths.HashKey(workspaceRoot)[..8];
        return $"workspace:{rootKey}/{rawPluginId}";
    }

    /// <summary>Normalizes and filters workspace plugin roots, rejecting missing directories
    /// and reparse points on either the plugins directory or its immediate parent.</summary>
    internal static IEnumerable<(string WorkspaceRoot, string PluginsRoot)> EnumerateValidWorkspacePluginRoots(
        Func<IReadOnlyList<(string WorkspaceRoot, string PluginsRoot)>> accessor)
    {
        foreach (var (rawWorkspaceRoot, rawPluginsRoot) in accessor())
        {
            if (string.IsNullOrWhiteSpace(rawWorkspaceRoot) || string.IsNullOrWhiteSpace(rawPluginsRoot)) continue;
            string workspaceRoot;
            string workspacePluginsRoot;
            try
            {
                workspaceRoot = WorkspacePaths.Normalize(rawWorkspaceRoot);
                workspacePluginsRoot = WorkspacePaths.Normalize(rawPluginsRoot);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            var parentDir = Path.GetDirectoryName(workspacePluginsRoot);
            if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && WorkspacePaths.IsReparsePoint(parentDir)) ||
                !Directory.Exists(workspacePluginsRoot) ||
                WorkspacePaths.IsReparsePoint(workspacePluginsRoot))
                continue;

            yield return (workspaceRoot, workspacePluginsRoot);
        }
    }

    /// <summary>Enumerates a plugin tree root followed by every contained local import target
    /// directory. Targets escaping <paramref name="treeRoot" /> are skipped (optionally invoking
    /// <paramref name="onOutOfRootImportTarget" />), and reparse points are rejected when
    /// <paramref name="rejectReparsePoints" /> is true.</summary>
    internal static IEnumerable<string> EnumeratePluginTreeDirectories(
        string treeRoot,
        bool rejectReparsePoints,
        Action<string>? onOutOfRootImportTarget = null)
    {
        var normalizedRoot = WorkspacePaths.Normalize(treeRoot);
        yield return normalizedRoot;
        foreach (var importTarget in PluginManifest.ReadLocalImportTargets(normalizedRoot))
        {
            var packageDirectory = Path.GetDirectoryName(importTarget);
            if (packageDirectory is null || !Directory.Exists(packageDirectory)) continue;
            if (rejectReparsePoints && WorkspacePaths.IsReparsePoint(packageDirectory)) continue;

            var normalized = WorkspacePaths.Normalize(packageDirectory);
            if (!WorkspacePaths.IsSameOrInside(normalized, normalizedRoot))
            {
                onOutOfRootImportTarget?.Invoke(normalized);
                continue;
            }

            yield return normalized;
        }
    }
}
