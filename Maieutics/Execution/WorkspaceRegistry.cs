namespace Maieutics.Execution;

/// <summary>Summary of one known workspace directory.</summary>
internal sealed record WorkspaceInfo(
    string RootPath,
    string Label,
    bool Managed,
    DateTimeOffset CreatedUtc);

/// <summary>Read-only listing entry combining workspace metadata and its mounted links.</summary>
internal sealed record WorkspaceListing(
    WorkspaceInfo Info,
    WorkspaceLinks Links);

/// <summary>
///     Owns active workspaces keyed purely by canonical <c>workspaceRoot</c> directory path.
///     Delegates directory layout to <see cref="WorkspaceLayout" /> and disk persistence to
///     <see cref="WorkspaceStore" />.
/// </summary>
internal sealed class WorkspaceRegistry
{
    private static StringComparer PathComparer => WorkspacePaths.PathComparer;

    private readonly Lock _gate = new();
    private readonly WorkspaceLayout _layout;
    private readonly WorkspaceStore _store;
    private readonly Dictionary<string, Workspace> _loadedWorkspaces = new(PathComparer);
    private readonly Dictionary<string, WorkspaceMetadata> _metadataByRoot = new(PathComparer);
    private readonly HashSet<string> _externalRoots = new(PathComparer);

    private bool _externalLocationsLoaded;
    private bool _initialized;

    public WorkspaceRegistry(ApplicationPaths paths)
    {
        _layout = new WorkspaceLayout(paths);
        _store = new WorkspaceStore(_layout);
    }

    internal string ManagedRoot => _layout.ManagedRoot;

    /// <summary>Performs idempotent startup initialization: creates <see cref="ManagedRoot" />
    /// when absent, migrates any legacy single-workspace layout into <c>legacy/</c>, and loads
    /// workspace discovery metadata.</summary>
    internal void Initialize()
    {
        lock (_gate)
        {
            EnsureInitializedLocked();
        }
    }

    /// <summary>Raised outside the registry lock when a workspace is created, opened, or removed.</summary>
    internal event Action? WorkspacesChanged;

    internal string GetPluginsRootPath(string workspaceRoot) =>
        _layout.GetPluginsRootPath(workspaceRoot);

    internal string GetPluginApprovalsPath(string workspaceRoot) =>
        _layout.GetPluginApprovalsPath(workspaceRoot);

    internal string GetPluginDataRoot(string workspaceRoot) =>
        _layout.GetPluginDataRoot(workspaceRoot);

    /// <summary>Lists every known workspace root paired with its authoritative plugins directory.</summary>
    internal IReadOnlyList<(string WorkspaceRoot, string PluginsRoot)> ListWorkspacePluginRoots()
    {
        return ListKnownRoots()
            .Select(root => (root, _layout.GetPluginsRootPath(root)))
            .ToArray();
    }

    internal bool IsManagedPath(string rootPath) => _layout.IsManagedPath(rootPath);

    /// <summary>Gets an existing workspace at <paramref name="rootPath" /> if it exists on disk
    /// (managed or manual), without creating a new directory.</summary>
    internal Workspace? TryGetByPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        string normalized;
        try
        {
            if (!Path.IsPathFullyQualified(rootPath)) return null;
            normalized = WorkspacePaths.Normalize(rootPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        lock (_gate)
        {
            if (PathComparer.Equals(normalized, _layout.ManagedRoot))
            {
                EnsureInitializedLocked();
                var legacy = _layout.LegacyWorkspaceRoot;
                if (Directory.Exists(legacy) && !WorkspacePaths.IsReparsePoint(legacy))
                    return LoadWorkspaceLocked(legacy, label: null, recordExternal: false);
                return null;
            }

            if (!Directory.Exists(normalized) || WorkspacePaths.IsReparsePoint(normalized))
            {
                _loadedWorkspaces.Remove(normalized);
                return null;
            }

            if (_loadedWorkspaces.TryGetValue(normalized, out var loaded)) return loaded;

            RefreshReadOnlyDiscoveryLocked();
            var isKnown = (IsManagedPath(normalized) && !_layout.IsInternalStateDirectory(normalized)) ||
                          _externalRoots.Contains(normalized);
            if (!isKnown) return null;

            return LoadWorkspaceLocked(normalized, label: null, recordExternal: false);
        }
    }

    /// <summary>Creates a new workspace under <see cref="ManagedRoot" /> using the managed naming
    /// strategy.</summary>
    internal Workspace CreateManaged(string? name = null, string? label = null, bool failIfExists = false)
    {
        Workspace created;
        lock (_gate)
        {
            EnsureInitializedLocked();
            string directoryName;
            string effectiveLabel;
            if (!string.IsNullOrWhiteSpace(name))
            {
                directoryName = WorkspaceLayout.ValidateManagedDirectoryName(name);
                effectiveLabel = WorkspaceLayout.NormalizeLabel(label, name.Trim());
                var candidate = Path.Combine(_layout.ManagedRoot, directoryName);
                if (Directory.Exists(candidate) || File.Exists(candidate))
                {
                    if (failIfExists)
                        throw new ArgumentException(
                            $"A workspace named '{directoryName}' already exists under '{_layout.ManagedRoot}'.",
                            nameof(name));
                    directoryName = _layout.AllocateUniqueManagedName(directoryName);
                }
            }
            else
            {
                var baseSlug = string.IsNullOrWhiteSpace(label) ? "workspace" : WorkspaceLayout.BuildSlug(label);
                directoryName = _layout.AllocateUniqueManagedName(baseSlug);
                effectiveLabel = WorkspaceLayout.NormalizeLabel(label, directoryName);
            }

            var targetPath = Path.Combine(_layout.ManagedRoot, directoryName);
            created = LoadWorkspaceLocked(targetPath, effectiveLabel, recordExternal: false);
        }

        WorkspacesChanged?.Invoke();
        return created;
    }

    /// <summary>Opens an existing workspace or initializes a new one at a manually chosen local
    /// directory path.</summary>
    internal Workspace OpenOrCreateAtPath(
        string rootPath,
        string? label = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (!Path.IsPathFullyQualified(rootPath))
            throw new ArgumentException("A manual workspace path must be an absolute path.", nameof(rootPath));

        var normalized = WorkspacePaths.Normalize(rootPath);
        var pathRoot = Path.GetPathRoot(normalized);
        if (pathRoot is not null && PathComparer.Equals(WorkspacePaths.Normalize(pathRoot), normalized))
            throw new ArgumentException("A filesystem root cannot be used as a workspace home.", nameof(rootPath));

        if (PathComparer.Equals(normalized, _layout.ManagedRoot))
            throw new ArgumentException(
                "The managed workspaces prefix directory cannot be opened directly as a single workspace.",
                nameof(rootPath));

        if (WorkspacePaths.IsStrictlyInside(_layout.ManagedRoot, normalized))
            throw new ArgumentException(
                $"The workspace path '{normalized}' encloses the managed workspaces root '{_layout.ManagedRoot}'.",
                nameof(rootPath));

        if (_layout.IsInternalStateDirectory(normalized))
            throw new ArgumentException(
                $"The path '{normalized}' is reserved for internal workspace state.",
                nameof(rootPath));

        if (File.Exists(normalized))
            throw new ArgumentException($"The path '{normalized}' is a file, not a directory.", nameof(rootPath));
        if (Directory.Exists(normalized) && WorkspacePaths.IsReparsePoint(normalized))
            throw new ArgumentException("The workspace home cannot be a symbolic link.", nameof(rootPath));

        Workspace opened;
        lock (_gate)
        {
            RefreshReadOnlyDiscoveryLocked();
            EnsureNoWorkspaceNestingLocked(normalized);
            EnsureInitializedLocked();

            var fallbackLabel = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : "Workspace";
            var effectiveLabel = string.IsNullOrWhiteSpace(label) ? null : WorkspaceLayout.NormalizeLabel(label, fallbackLabel);
            opened = LoadWorkspaceLocked(
                normalized,
                effectiveLabel,
                recordExternal: !IsManagedPath(normalized));
        }

        WorkspacesChanged?.Invoke();
        return opened;
    }

    /// <summary>Canonicalizes a persisted workspace root path, resolving symlinked ancestors and
    /// case aliases, and mapping a legacy <c>&lt;DataRoot&gt;/workspaces</c> path to the migrated
    /// <c>legacy</c> home when present.</summary>
    internal string? CanonicalizeWorkspaceRoot(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return rootPath;
        if (!Path.IsPathFullyQualified(rootPath)) return rootPath;
        string normalized;
        try
        {
            normalized = WorkspacePaths.Normalize(rootPath);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return rootPath;
        }

        if (PathComparer.Equals(normalized, _layout.ManagedRoot))
        {
            var legacy = _layout.LegacyWorkspaceRoot;
            if (Directory.Exists(legacy) && !WorkspacePaths.IsReparsePoint(legacy))
                return WorkspacePaths.Normalize(legacy);
        }

        return normalized;
    }

    /// <summary>Lists every currently available workspace without mutating directories,
    /// metadata files, or physical links on disk. Temporarily unavailable external mounts are
    /// skipped without removing their persisted bookmarks.</summary>
    internal IReadOnlyList<WorkspaceListing> ListWorkspaces()
    {
        lock (_gate)
        {
            RefreshReadOnlyDiscoveryLocked();

            var roots = _metadataByRoot.Keys
                .Concat(_externalRoots)
                .Distinct(PathComparer)
                .Where(static root => Directory.Exists(root) && !WorkspacePaths.IsReparsePoint(root))
                .ToArray();
            var results = new List<WorkspaceListing>(roots.Length);
            foreach (var root in roots)
            {
                var links = _loadedWorkspaces.TryGetValue(root, out var loaded)
                    ? loaded.Capture().Links ?? WorkspaceLinks.FromRecords([])
                    : _store.ReadLinksReadOnly(root);
                results.Add(new WorkspaceListing(BuildInfoLocked(root), links));
            }

            results.Sort(static (left, right) => right.Info.CreatedUtc.CompareTo(left.Info.CreatedUtc));
            return results;
        }
    }

    /// <summary>Returns all currently available workspace root paths without mutating disk.</summary>
    internal IReadOnlyList<string> ListKnownRoots()
    {
        lock (_gate)
        {
            RefreshReadOnlyDiscoveryLocked();
            return _metadataByRoot.Keys
                .Concat(_externalRoots)
                .Distinct(PathComparer)
                .Where(static root => Directory.Exists(root) && !WorkspacePaths.IsReparsePoint(root))
                .OrderBy(static root => root, PathComparer)
                .ToArray();
        }
    }

    internal WorkspaceInfo? TryGetInfo(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        var normalized = WorkspacePaths.Normalize(rootPath);
        lock (_gate)
        {
            RefreshReadOnlyDiscoveryLocked();
            return _metadataByRoot.ContainsKey(normalized) ? BuildInfoLocked(normalized) : null;
        }
    }

    internal string GetPermissionsProfilePath(string workspaceRoot) =>
        _layout.GetPermissionsProfilePath(workspaceRoot);

    /// <summary>Fast local check for whether <paramref name="rootPath" /> is an existing,
    /// non-symlink managed workspace with no user files, scratch files, or mounted projects.</summary>
    internal bool IsEmptyManagedCandidate(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        var normalized = WorkspacePaths.Normalize(rootPath);
        if (!IsManagedPath(normalized)) return false;
        return Directory.Exists(normalized) &&
               !WorkspacePaths.IsReparsePoint(normalized) &&
               WorkspaceLayout.IsEmptyManagedWorkspace(normalized);
    }

    /// <summary>Removes an auto-allocated managed workspace directory only when it holds no
    /// user files, scratch files, or mounted projects and <paramref name="canDelete" /> (when
    /// supplied) still approves under the registry lock.</summary>
    internal bool TryDeleteEmptyManaged(
        string rootPath,
        Func<bool>? canDelete = null,
        bool notify = true)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        var normalized = WorkspacePaths.Normalize(rootPath);
        if (!IsManagedPath(normalized)) return false;

        lock (_gate)
        {
            if (canDelete is not null && !canDelete()) return false;
            if (!Directory.Exists(normalized) || WorkspacePaths.IsReparsePoint(normalized)) return false;
            if (!WorkspaceLayout.IsEmptyManagedWorkspace(normalized)) return false;
            try
            {
                Directory.Delete(normalized, recursive: true);
                _loadedWorkspaces.Remove(normalized);
                _metadataByRoot.Remove(normalized);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        if (notify) RaiseWorkspacesChanged();
        return true;
    }

    internal void RaiseWorkspacesChanged() => WorkspacesChanged?.Invoke();

    private void EnsureInitializedLocked()
    {
        if (_initialized) return;

        Directory.CreateDirectory(_layout.ManagedRoot);
        if (WorkspacePaths.IsReparsePoint(_layout.ManagedRoot))
            throw new InvalidOperationException(
                $"The managed workspaces directory '{_layout.ManagedRoot}' cannot be a symbolic link.");

        LegacyWorkspaceMigrator.MigrateIfNeeded(
            _layout.ManagedRoot,
            WorkspaceStore.ReadMetadataFromFileOrDefault,
            WorkspaceStore.WriteMetadataToFile);
        RefreshReadOnlyDiscoveryLocked();
        _initialized = true;
    }

    private void RefreshReadOnlyDiscoveryLocked()
    {
        foreach (var full in _store.DiscoverManagedRoots())
        {
            if (!_metadataByRoot.ContainsKey(full))
                _metadataByRoot[full] = _store.ReadMetadataOrDefault(full);
        }

        if (!_externalLocationsLoaded)
        {
            _externalLocationsLoaded = true;
            foreach (var normalized in _store.LoadExternalLocations())
            {
                _externalRoots.Add(normalized);
                if (!_metadataByRoot.ContainsKey(normalized))
                    _metadataByRoot[normalized] = _store.ReadMetadataOrDefault(normalized);
            }
        }
    }

    private Workspace LoadWorkspaceLocked(
        string rootPath,
        string? label,
        bool recordExternal)
    {
        var normalized = WorkspacePaths.Normalize(rootPath);
        EnsureNoWorkspaceNestingLocked(normalized);

        var isManaged = IsManagedPath(normalized);
        var alreadyKnownExternal = !isManaged && _externalRoots.Contains(normalized);

        if (!_loadedWorkspaces.TryGetValue(normalized, out var workspace))
        {
            var registryPath = _layout.GetExternalLinkRegistryPath(normalized);
            var home = WorkspaceHome.EnsureDirectory(normalized, registryPath);
            workspace = Workspace.Create(home);
            _loadedWorkspaces[normalized] = workspace;
        }

        WorkspaceMetadata existing;
        if (_metadataByRoot.TryGetValue(normalized, out var known))
        {
            existing = known;
        }
        else if (isManaged || alreadyKnownExternal)
        {
            existing = _store.ReadMetadataOrDefault(normalized);
        }
        else
        {
            var leaf = Path.GetFileName(normalized);
            existing = new WorkspaceMetadata(
                string.IsNullOrWhiteSpace(leaf) ? "Workspace" : leaf,
                DateTimeOffset.UtcNow);
        }

        var updatedLabel = label ?? existing.Label;
        var metadata = existing with { Label = updatedLabel };
        if (!_metadataByRoot.ContainsKey(normalized) || metadata != existing ||
            !File.Exists(_layout.GetMetadataPath(normalized)))
        {
            _metadataByRoot[normalized] = metadata;
            _store.WriteMetadata(normalized, metadata);
        }

        if (recordExternal && _externalRoots.Add(normalized))
            _store.SaveExternalLocations(_externalRoots);

        return workspace;
    }

    private void EnsureNoWorkspaceNestingLocked(string candidate)
    {
        foreach (var existing in _metadataByRoot.Keys.Concat(_externalRoots).Distinct(PathComparer))
        {
            if (PathComparer.Equals(existing, candidate)) continue;
            if (!Directory.Exists(existing) || WorkspacePaths.IsReparsePoint(existing)) continue;
            if (WorkspacePaths.IsStrictlyInside(candidate, existing) ||
                WorkspacePaths.IsStrictlyInside(existing, candidate))
                throw new ArgumentException(
                    $"The workspace path '{candidate}' overlaps existing workspace '{existing}'.",
                    nameof(candidate));
        }
    }

    private WorkspaceInfo BuildInfoLocked(string rootPath)
    {
        var metadata = _metadataByRoot.TryGetValue(rootPath, out var existing)
            ? existing
            : _store.ReadMetadataOrDefault(rootPath);
        var fallback = Path.GetFileName(rootPath) is { Length: > 0 } leaf ? leaf : rootPath;
        return new WorkspaceInfo(
            rootPath,
            WorkspaceLayout.NormalizeLabel(metadata.Label, fallback),
            IsManagedPath(rootPath),
            metadata.CreatedUtc);
    }
}
