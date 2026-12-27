using Maieutics.Compatibility;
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
    string? overlayWorkspaceRoot = null,
    string? overlayWorkspacePluginsRoot = null,
    Func<MaieuticsCompatibilityOptions>? compatibilityOptions = null)
{
    private MaieuticsCompatibilityOptions CompatibilityOptions =>
        compatibilityOptions?.Invoke() ?? new MaieuticsCompatibilityOptions();

    /// <summary>The plugin set discovery resolved, ready to publish. Discovery shells out to
    /// the Deno toolchain and the npm/jsr registries, so it is deliberately separate from
    /// host startup: it runs outside both the lifecycle gate and the state gate, and
    /// only its result is published under them.</summary>
    internal readonly record struct PluginStartupPlan(
        IReadOnlyList<PluginDescriptor> Enabled,
        PluginImportMergeResult ImportMerge,
        HashSet<string> LocalRoots,
        HashSet<string> LocalProcessIsolatedRoots,
        bool LocalWorkers,
        IReadOnlyDictionary<string, string> OverlaidUserRoots);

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
        var user = await ScanPluginsAsync(cancellationToken).ConfigureAwait(false);
        var knownUserIds = user.Select(static descriptor => descriptor.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var external in ScanExternalCompatibilityPlugins())
            if (knownUserIds.Add(external.Id))
                user.Add(external);
        var workspace = await ScanOverlayWorkspacePluginsAsync(cancellationToken).ConfigureAwait(false);
        var overlaidUserRoots = new Dictionary<string, string>(StringComparer.Ordinal);
        var overlaid = OverlayDescriptors(builtIn, user, workspace, logger, overlaidUserRoots);
        var graph = PluginDependencyGraph.Validate(overlaid);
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
            localWorkers,
            overlaidUserRoots);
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
        !_registryInputs.SequenceEqual(RegistryImports(pluginsRoot)) ||
        (_registryInputs.Length > 0 && _registryLock != File.GetLastWriteTimeUtc(Path.Combine(pluginsRoot, "deno.lock"))) ||
        (!string.IsNullOrWhiteSpace(overlayWorkspacePluginsRoot) &&
         (!_workspaceRegistryInputs.SequenceEqual(RegistryImports(overlayWorkspacePluginsRoot)) ||
          (_workspaceRegistryInputs.Length > 0 &&
           _workspaceRegistryLock != File.GetLastWriteTimeUtc(Path.Combine(overlayWorkspacePluginsRoot, "deno.lock")))));

    private readonly PluginRegistryResolver _registryResolver = new();
    private readonly PluginRegistryResolver _workspaceRegistryResolver = new();
    private PluginImportEntry[] _registryInputs = [];
    private DateTime _registryLock;
    private PluginImportEntry[] _workspaceRegistryInputs = [];
    private DateTime _workspaceRegistryLock;

    private static PluginImportEntry[] RegistryImports(string root) => PluginManifest.ReadImports(root)
        .Where(entry => !PluginHostModule.ReservedImportKeys.Contains(entry.Key) &&
                        (entry.Value.StartsWith("jsr:", StringComparison.Ordinal) ||
                         entry.Value.StartsWith("npm:", StringComparison.Ordinal)))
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
        var inputs = RegistryImports(pluginsRoot);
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
        AddScannedDescriptor(result, projectDirectory, allowStandalone: false);

        foreach (var importTarget in PluginManifest.ReadLocalImportTargets(projectDirectory))
        {
            var packageDirectory = ImportTargetDirectory(importTarget);
            if (packageDirectory is null) continue;
            AddScannedDescriptor(result, packageDirectory, allowStandalone: true);
        }
        return result;
    }

    private static string? ImportTargetDirectory(string importTarget)
    {
        if (Directory.Exists(importTarget)) return importTarget;
        var parent = Path.GetDirectoryName(importTarget);
        return parent is not null && Directory.Exists(parent) ? parent : null;
    }

    private List<PluginDescriptor> ScanExternalCompatibilityPlugins()
    {
        var result = new List<PluginDescriptor>();
        var options = CompatibilityOptions;
        if (!options.ExternalPluginAdapters) return result;
        foreach (var root in options.NormalizedExternalRoots())
        {
            if (!Directory.Exists(root) || WorkspacePaths.IsReparsePoint(root))
            {
                logger.LogWarning(
                    "Configured external plugin root '{Directory}' does not exist or is a linked directory and is skipped.",
                    root);
                continue;
            }

            if (HasExplicitManifest(root))
            {
                AddScannedDescriptor(result, root, allowStandalone: true);
                continue;
            }

            string[] children;
            try
            {
                children = Directory.EnumerateDirectories(root)
                    .OrderBy(static path => path, StringComparer.Ordinal).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    "Configured external plugin root '{Directory}' cannot be enumerated: {Failure}.",
                    root, exception.Message);
                continue;
            }

            foreach (var child in children.Take(128))
            {
                if (WorkspacePaths.IsReparsePoint(child)) continue;
                AddScannedDescriptor(result, child, allowStandalone: true);
            }
        }

        return result;
    }

    private static bool HasExplicitManifest(string directory) =>
        File.Exists(Path.Combine(directory, "maieutics.json")) ||
        File.Exists(Path.Combine(directory, ".claude-plugin", "plugin.json")) ||
        CompatibilityPluginAdapters.HasStandaloneAssets(directory);

    /// <summary>Adds one scanned plugin directory when it loads and does not require
    /// process isolation. A directory that carries declarations (maieutics.json or an
    /// mcp.json data file) but fails to load is an authoring error, so it degrades
    /// visibly instead of silently disappearing from the plugin set.</summary>
    private void AddScannedDescriptor(
        List<PluginDescriptor> result,
        string directory,
        bool allowStandalone = true)
    {
        if (!CompatibilityPluginAdapters.TryLoad(
                directory,
                manifestVariables,
                CompatibilityOptions,
                allowStandalone,
                out var format,
                out var descriptor,
                out var error))
        {
            if (format != PluginManifestFormat.Native ||
                File.Exists(Path.Combine(directory, "maieutics.json")) ||
                File.Exists(Path.Combine(directory, "mcp.json")) ||
                File.Exists(Path.Combine(directory, ".claude-plugin", "plugin.json")))
                logger.LogWarning(
                    "Plugin directory '{Directory}' failed to load and is skipped ({Failure}).",
                    directory,
                    error);
            return;
        }

        if (descriptor is not null && !PluginHostManager.RequiresProcessIsolation(descriptor))
            result.Add(descriptor);
    }

    /// <summary>Combines built-in, user, and optional workspace plugin descriptors into one
    /// deduplicated set keyed by plugin id and ES module package name. Built-in entries are
    /// reserved; a workspace plugin matching a user plugin's id or package name replaces it in
    /// this workspace's dependency graph while retaining workspace provenance for permissions,
    /// approvals, and auditing.</summary>
    internal static IReadOnlyList<PluginDescriptor> OverlayDescriptors(
        IReadOnlyList<PluginDescriptor> builtIn,
        IReadOnlyList<PluginDescriptor> user,
        IReadOnlyList<PluginDescriptor> workspace,
        ILogger? logger = null,
        IDictionary<string, string>? overlaidUserRoots = null)
    {
        var order = new List<string>(builtIn.Count + user.Count + workspace.Count);
        var byId = new Dictionary<string, PluginDescriptor>(StringComparer.Ordinal);
        var idByName = new Dictionary<string, string>(StringComparer.Ordinal);

        void Add(PluginDescriptor descriptor)
        {
            byId[descriptor.Id] = descriptor;
            idByName[descriptor.Name] = descriptor.Id;
            order.Add(descriptor.Id);
        }

        void Remove(string id)
        {
            if (!byId.Remove(id, out var removed)) return;
            if (idByName.TryGetValue(removed.Name, out var mappedId) && mappedId == id)
                idByName.Remove(removed.Name);
            order.Remove(id);
        }

        foreach (var descriptor in builtIn)
        {
            if (byId.ContainsKey(descriptor.Id) || idByName.ContainsKey(descriptor.Name))
                continue;
            Add(descriptor);
        }

        foreach (var descriptor in user)
        {
            PluginDescriptor? conflict = null;
            if (byId.TryGetValue(descriptor.Id, out var idConflict))
                conflict = idConflict;
            else if (idByName.TryGetValue(descriptor.Name, out var existingId) &&
                     byId.TryGetValue(existingId, out var nameConflict))
                conflict = nameConflict;

            if (conflict is not null)
            {
                if (conflict.IsBuiltIn)
                    logger?.LogWarning(
                        "User plugin '{PluginId}' ({PluginName}) at '{Directory}' cannot override built-in plugin '{BuiltInId}' and is skipped.",
                        descriptor.Id,
                        descriptor.Name,
                        descriptor.RootDirectory,
                        conflict.Id);
                continue;
            }

            Add(descriptor);
        }

        foreach (var descriptor in workspace)
        {
            var collisions = new List<PluginDescriptor>(2);
            if (byId.TryGetValue(descriptor.Id, out var idConflict))
                collisions.Add(idConflict);
            if (idByName.TryGetValue(descriptor.Name, out var existingId) &&
                byId.TryGetValue(existingId, out var nameConflict) &&
                !collisions.Any(existing => existing.Id == nameConflict.Id))
                collisions.Add(nameConflict);

            if (collisions.Any(static existing => existing.IsBuiltIn))
            {
                var builtInConflict = collisions.First(static existing => existing.IsBuiltIn);
                logger?.LogWarning(
                    "Workspace plugin '{PluginId}' ({PluginName}) for '{WorkspaceRoot}' cannot override built-in plugin '{BuiltInId}' and is skipped.",
                    descriptor.Id,
                    descriptor.Name,
                    descriptor.WorkspaceRoot,
                    builtInConflict.Id);
                continue;
            }

            if (collisions.Any(static existing => existing.Scope == PluginScope.Workspace))
                continue;

            var insertAt = -1;
            PluginDescriptor effective = descriptor;
            foreach (var existing in collisions)
            {
                var index = order.IndexOf(existing.Id);
                if (index >= 0 && (insertAt < 0 || index < insertAt))
                    insertAt = index;
                Remove(existing.Id);

                // When both the user plugins root and workspace plugins root share the same
                // directory id (for example "plugins"), carry over non-conflicting user imports
                // while keeping Workspace scope and WorkspaceRoot provenance so workspace import
                // overrides always undergo workspace approval and auditing.
                if (existing.Scope == PluginScope.User &&
                    string.Equals(existing.Id, descriptor.Id, StringComparison.Ordinal))
                {
                    if (overlaidUserRoots is not null)
                        overlaidUserRoots[effective.Id] = existing.RootDirectory;
                    var mergedImports = MergeOverlayImports(
                        existing.RootDirectory, existing.Imports,
                        effective.RootDirectory, effective.Imports);
                    effective = effective with { Imports = mergedImports };
                }

                logger?.LogInformation(
                    "Workspace plugin '{PluginId}' ({PluginName}) from '{WorkspaceDir}' overlays user plugin '{UserId}' from '{UserDir}' for workspace '{WorkspaceRoot}'.",
                    effective.Id,
                    effective.Name,
                    effective.RootDirectory,
                    existing.Id,
                    existing.RootDirectory,
                    descriptor.WorkspaceRoot);
            }

            byId[effective.Id] = effective;
            idByName[effective.Name] = effective.Id;
            if (insertAt >= 0 && insertAt <= order.Count)
                order.Insert(insertAt, effective.Id);
            else
                order.Add(effective.Id);
        }

        var result = new List<PluginDescriptor>(order.Count);
        foreach (var id in order)
            result.Add(byId[id]);
        return result;
    }

    /// <summary>Merges base user-root imports with workspace-root imports when both roots
    /// share the same plugin directory id (for example <c>plugins</c>). Non-conflicting base
    /// imports are absolutized against <paramref name="baseRootDirectory" /> so sibling user
    /// sub-plugins remain resolvable; on key collision the workspace entry wins.</summary>
    internal static IReadOnlyList<PluginImportEntry> MergeOverlayImports(
        string baseRootDirectory,
        IReadOnlyList<PluginImportEntry> baseImports,
        string overlayRootDirectory,
        IReadOnlyList<PluginImportEntry> overlayImports)
    {
        if (baseImports.Count == 0) return overlayImports;
        if (overlayImports.Count == 0)
            return baseImports.Select(entry => AbsolutizeImportEntry(baseRootDirectory, entry)).ToArray();

        var merged = new Dictionary<string, PluginImportEntry>(StringComparer.Ordinal);
        var keys = new List<string>(baseImports.Count + overlayImports.Count);
        foreach (var entry in baseImports)
        {
            var resolved = AbsolutizeImportEntry(baseRootDirectory, entry);
            if (merged.TryAdd(resolved.Key, resolved))
                keys.Add(resolved.Key);
            else
                merged[resolved.Key] = resolved;
        }

        foreach (var entry in overlayImports)
        {
            var resolved = AbsolutizeImportEntry(overlayRootDirectory, entry);
            if (merged.TryAdd(resolved.Key, resolved))
                keys.Add(resolved.Key);
            else
                merged[resolved.Key] = resolved;
        }

        var result = new List<PluginImportEntry>(keys.Count);
        foreach (var key in keys)
            result.Add(merged[key]);
        return result;
    }

    private static PluginImportEntry AbsolutizeImportEntry(string rootDirectory, PluginImportEntry entry)
    {
        if (!entry.Value.StartsWith("./", StringComparison.Ordinal) &&
            !entry.Value.StartsWith("../", StringComparison.Ordinal) &&
            !Path.IsPathRooted(entry.Value))
            return entry;

        try
        {
            var absolute = new Uri(Path.GetFullPath(Path.Combine(rootDirectory, entry.Value))).AbsoluteUri;
            return entry with { Value = absolute };
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or UriFormatException)
        {
            return entry;
        }
    }

    /// <summary>Returns whether <paramref name="workspacePluginsRoot" /> exists (not via a
    /// reparse point) and contains at least one plugin manifest, MCP data file, or non-SDK
    /// registry plugin import.</summary>
    internal static bool HasWorkspacePlugins(string? workspacePluginsRoot) =>
        TryComputeWorkspacePluginsStamp(workspacePluginsRoot) is not null;

    /// <summary>Single-pass probe over <paramref name="workspacePluginsRoot" />: returns
    /// <see langword="null" /> when the workspace declares no local manifests, MCP data files,
    /// or non-SDK registry imports, or a deterministic file-metadata stamp when it does.</summary>
    internal static string? TryComputeWorkspacePluginsStamp(string? workspacePluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(workspacePluginsRoot)) return null;
        string normalized;
        try
        {
            normalized = WorkspacePaths.Normalize(workspacePluginsRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var parentDir = Path.GetDirectoryName(normalized);
        if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && WorkspacePaths.IsReparsePoint(parentDir)) ||
            !Directory.Exists(normalized) ||
            WorkspacePaths.IsReparsePoint(normalized))
            return null;

        var hasPlugins = false;
        var builder = new System.Text.StringBuilder();
        try
        {
            foreach (var candidateDir in EnumeratePluginTreeDirectories(normalized, rejectReparsePoints: true))
            {
                var denoJson = Path.Combine(candidateDir, "deno.json");
                var maieuticsJson = Path.Combine(candidateDir, "maieutics.json");
                var mcpJson = Path.Combine(candidateDir, "mcp.json");
                var denoLock = Path.Combine(candidateDir, "deno.lock");
                var claudeManifest = Path.Combine(candidateDir, ".claude-plugin", "plugin.json");
                var claudeMcp = Path.Combine(candidateDir, ".mcp.json");
                var claudeHooks = Path.Combine(candidateDir, "hooks", "hooks.json");
                if (AppendFileStamp(builder, maieuticsJson)) hasPlugins = true;
                if (AppendFileStamp(builder, mcpJson)) hasPlugins = true;
                if (AppendFileStamp(builder, claudeManifest)) hasPlugins = true;
                if (AppendFileStamp(builder, claudeMcp)) hasPlugins = true;
                AppendFileStamp(builder, claudeHooks);
                AppendFileStamp(builder, denoJson);
                AppendFileStamp(builder, denoLock);
                if (Directory.Exists(Path.Combine(candidateDir, "commands")) ||
                    Directory.Exists(Path.Combine(candidateDir, "agents")) ||
                    Directory.Exists(Path.Combine(candidateDir, "skills")))
                    hasPlugins = true;
            }

            if (!hasPlugins && RegistryImports(normalized).Length > 0)
                hasPlugins = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        return hasPlugins ? builder.ToString() : null;
    }

    private static bool AppendFileStamp(System.Text.StringBuilder builder, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        builder.Append(path)
            .Append('|')
            .Append(info.Length)
            .Append('|')
            .Append(info.LastWriteTimeUtc.Ticks)
            .Append('\n');
        return true;
    }

    /// <summary>Discovers workspace-layer plugins for this host's single overlaid workspace
    /// (<c>.maieutics/plugins</c> for managed workspaces, <c>.external-state/&lt;hash&gt;/plugins</c>
    /// for external manual workspaces). Reparse points and import targets escaping the plugins
    /// root are rejected; descriptors keep their natural module id while carrying
    /// <see cref="PluginScope.Workspace" /> and <see cref="PluginDescriptor.WorkspaceRoot" />
    /// provenance for permissions, approvals, and auditing.</summary>
    private async Task<List<PluginDescriptor>> ScanOverlayWorkspacePluginsAsync(CancellationToken cancellationToken)
    {
        var result = new List<PluginDescriptor>();
        if (string.IsNullOrWhiteSpace(overlayWorkspaceRoot) || string.IsNullOrWhiteSpace(overlayWorkspacePluginsRoot))
            return result;

        string workspaceRoot;
        string workspacePluginsRoot;
        try
        {
            workspaceRoot = WorkspacePaths.Normalize(overlayWorkspaceRoot);
            workspacePluginsRoot = WorkspacePaths.Normalize(overlayWorkspacePluginsRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return result;
        }

        var parentDir = Path.GetDirectoryName(workspacePluginsRoot);
        if ((!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && WorkspacePaths.IsReparsePoint(parentDir)) ||
            !Directory.Exists(workspacePluginsRoot) ||
            WorkspacePaths.IsReparsePoint(workspacePluginsRoot))
            return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var workspaceVariables = manifestVariables?.WithWorkspace(workspaceRoot);

        void AddWorkspaceDescriptor(PluginDescriptor descriptor)
        {
            if (PluginHostManager.RequiresProcessIsolation(descriptor)) return;
            if (!seen.Add(descriptor.Id)) return;

            var scoped = descriptor with
            {
                Scope = PluginScope.Workspace,
                WorkspaceRoot = workspaceRoot
            };
            result.Add(scoped);
            logger.LogInformation(
                "Discovered workspace plugin '{PluginId}' for workspace '{WorkspaceRoot}' with {WorkerCount} worker entrypoint(s).",
                LogText.Escape(scoped.Id),
                LogText.Escape(workspaceRoot),
                scoped.Workers.Count);
        }

        foreach (var candidateDir in EnumeratePluginTreeDirectories(workspacePluginsRoot, rejectReparsePoints: true))
        {
            if (!CompatibilityPluginAdapters.TryLoad(
                    candidateDir,
                    workspaceVariables,
                    CompatibilityOptions,
                    allowStandalone: true,
                    out var format,
                    out var descriptor,
                    out var error) || descriptor is null)
            {
                if (format != PluginManifestFormat.Native ||
                    File.Exists(Path.Combine(candidateDir, "maieutics.json")) ||
                    File.Exists(Path.Combine(candidateDir, "mcp.json")) ||
                    File.Exists(Path.Combine(candidateDir, ".claude-plugin", "plugin.json")))
                    logger.LogWarning(
                        "Workspace plugin directory '{Directory}' failed to load and is skipped ({Failure}).",
                        LogText.Escape(candidateDir),
                        LogText.Escape(error));
                continue;
            }

            AddWorkspaceDescriptor(descriptor);
        }

        _workspaceRegistryLock = File.GetLastWriteTimeUtc(Path.Combine(workspacePluginsRoot, "deno.lock"));
        var inputs = RegistryImports(workspacePluginsRoot);
        var resolved = await _workspaceRegistryResolver.ResolveAsync(
            inputs,
            executable,
            workspacePluginsRoot,
            cancellationToken).ConfigureAwait(false);
        _workspaceRegistryInputs = inputs;
        foreach (var entry in resolved)
        {
            if (entry.Descriptor is not null) AddWorkspaceDescriptor(entry.Descriptor);
            foreach (var diagnostic in entry.Diagnostics)
                logger.LogWarning("{Diagnostic}.", LogText.Escape(diagnostic));
        }

        return result;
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
            var packageDirectory = ImportTargetDirectory(importTarget);
            if (packageDirectory is null) continue;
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
