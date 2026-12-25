using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Permissions;
using Maieutics.Skills;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Execution;

/// <summary>Self-describing metadata stored in <c>&lt;workspaceRoot&gt;/.maieutics/workspace.json</c>.</summary>
internal sealed record WorkspaceMetadata(
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("editorWorkspaceId")] string? EditorWorkspaceId,
    [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc);

/// <summary>Bookmark list of manually located workspace roots outside the default managed prefix.</summary>
internal sealed record WorkspaceLocationsDocument(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("externalRoots")] string[] ExternalRoots);

/// <summary>Summary of one known workspace directory.</summary>
internal sealed record WorkspaceInfo(
    string RootPath,
    string Label,
    bool Managed,
    string? EditorWorkspaceId,
    DateTimeOffset CreatedUtc);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkspaceMetadata))]
[JsonSerializable(typeof(WorkspaceLocationsDocument))]
internal sealed partial class WorkspaceRegistryJsonContext : JsonSerializerContext;

/// <summary>
///     Owns all active workspaces keyed purely by canonical <c>workspaceRoot</c> directory path.
///     Supports both managed workspaces under <c>&lt;DataRoot&gt;/workspaces/&lt;name&gt;/</c>
///     and manually chosen workspace locations anywhere on disk. Each workspace holds its own
///     <see cref="Workspace" /> home (<c>projects/</c>, <c>scratch/</c>, <c>.maieutics/</c>) and
///     lazily created <see cref="SkillCatalog" /> watcher, disposed deterministically together.
/// </summary>
internal sealed class WorkspaceRegistry(
    ApplicationPaths paths,
    SkillsOptions skillsOptions,
    TimeProvider timeProvider,
    ILogger<SkillCatalog> skillLogger) : IAsyncDisposable, IPluginSkillSink
{
    internal const string MetadataFileName = "workspace.json";
    internal const string LocationsFileName = "locations.json";
    internal const string PermissionsFileName = "permissions.json";
    internal const string LegacyWorkspaceDirectoryName = "legacy";
    private const string LegacyMigrationStagingDirectoryName = ".legacy-migrating";
    private const string ExternalStateDirectoryName = ".external-state";
    private const int CurrentLocationsVersion = 1;
    private const int MaximumSlugLength = 32;
    private const int MaximumLabelLength = 200;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private readonly string _managedRoot = NormalizePath(Path.Combine(paths.DataRoot, "workspaces"));
    private readonly string _locationsPath = Path.Combine(NormalizePath(Path.Combine(paths.DataRoot, "workspaces")), LocationsFileName);
    private readonly string _externalStateRoot = Path.Combine(NormalizePath(Path.Combine(paths.DataRoot, "workspaces")), ExternalStateDirectoryName);
    private readonly SkillsOptions _skillsOptions = skillsOptions;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<SkillCatalog> _skillLogger = skillLogger;
    private readonly Workspace? _fixedWorkspace;
    private readonly SkillCatalog? _fixedSkillCatalog;
    private readonly Dictionary<string, Workspace> _loadedWorkspaces = new(PathComparer);
    private readonly Dictionary<string, WorkspaceMetadata> _metadataByRoot = new(PathComparer);
    private readonly Dictionary<string, SkillCatalog> _skillCatalogs = new(PathComparer);
    private readonly HashSet<string> _externalRoots = new(PathComparer);
    private readonly Dictionary<string, (IReadOnlyList<SkillDescriptor> Descriptors, string? OwnerWorkspaceRoot)> _pluginSkills =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _workspacePluginContributionsEnabled = new(PathComparer);
    private readonly Dictionary<string, CachedPermissionsProfile> _permissionsProfiles = new(PathComparer);
    private readonly TaskCompletionSource _disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SkillCatalog? _sharedSkillCatalog;
    private bool _pluginContributionsEnabled = true;
    private bool _discovered;
    private int _disposeState;

    private WorkspaceRegistry(Workspace fixedWorkspace, SkillCatalog? fixedSkillCatalog)
        : this(
            new ApplicationPaths(NormalizePath(fixedWorkspace.RootPath), string.Empty, null, string.Empty),
            new SkillsOptions { Enabled = false },
            TimeProvider.System,
            NullLogger<SkillCatalog>.Instance)
    {
        _fixedWorkspace = fixedWorkspace;
        _fixedSkillCatalog = fixedSkillCatalog;
        _managedRoot = NormalizePath(fixedWorkspace.RootPath);
        _locationsPath = string.Empty;
        _externalStateRoot = string.Empty;
        _loadedWorkspaces[_managedRoot] = fixedWorkspace;
        _metadataByRoot[_managedRoot] = new WorkspaceMetadata(
            Path.GetFileName(_managedRoot) is { Length: > 0 } name ? name : "Workspace",
            null,
            DateTimeOffset.UtcNow);
        _discovered = true;
    }

    private sealed record CachedPermissionsProfile(DateTime LastWriteUtc, long Length, PermissionLayer? Layer);

    internal static WorkspaceRegistry Fixed(Workspace workspace, SkillCatalog? skillCatalog = null) =>
        new(workspace, skillCatalog);

    internal string ManagedRoot => _managedRoot;

    internal bool IsFixedSingleWorkspace => _fixedWorkspace is not null;

    internal Workspace? FixedWorkspace => _fixedWorkspace;

    /// <summary>Raised outside the registry lock when a workspace is created, opened, or removed.</summary>
    internal event Action? WorkspacesChanged;

    /// <summary>Gets the authoritative plugins root for <paramref name="workspaceRoot" />:
    /// <c>&lt;workspaceRoot&gt;/.maieutics/plugins</c> for managed workspaces, and isolated under
    /// <c>.external-state/&lt;hash&gt;/plugins</c> for external manual workspaces so untrusted
    /// external directories cannot inject manifests or Deno imports.</summary>
    internal string GetPluginsRootPath(string workspaceRoot)
    {
        var normalized = NormalizePath(workspaceRoot);
        if (IsManagedPath(normalized) || string.IsNullOrEmpty(_externalStateRoot))
            return Path.Combine(normalized, WorkspaceHome.StateDirectoryName, "plugins");
        return Path.Combine(_externalStateRoot, ExternalStateKey(normalized), "plugins");
    }

    /// <summary>Lists every known workspace root paired with its authoritative plugins directory.</summary>
    internal IReadOnlyList<(string WorkspaceRoot, string PluginsRoot)> ListWorkspacePluginRoots()
    {
        return ListKnownRoots()
            .Select(root => (root, GetPluginsRootPath(root)))
            .ToArray();
    }

    internal bool IsManagedPath(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        var normalized = NormalizePath(rootPath);
        var parent = Path.GetDirectoryName(normalized);
        return parent is not null && PathComparer.Equals(NormalizePath(parent), _managedRoot);
    }

    /// <summary>Gets an existing workspace at <paramref name="rootPath" /> if it exists on disk
    /// (managed or manual), without creating a new directory.</summary>
    internal Workspace? TryGetByPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        string normalized;
        try
        {
            if (!Path.IsPathFullyQualified(rootPath)) return null;
            normalized = NormalizePath(rootPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null)
                return PathComparer.Equals(normalized, _managedRoot) ? _fixedWorkspace : null;

            EnsureDiscoveredLocked();
            if (PathComparer.Equals(normalized, _managedRoot))
            {
                var legacy = Path.Combine(_managedRoot, LegacyWorkspaceDirectoryName);
                if (Directory.Exists(legacy) && !IsReparsePoint(legacy))
                    return LoadWorkspaceLocked(legacy, label: null, editorWorkspaceId: null, recordExternal: false);
                return null;
            }

            if (!Directory.Exists(normalized) || IsReparsePoint(normalized))
            {
                _loadedWorkspaces.Remove(normalized);
                return null;
            }

            if (_loadedWorkspaces.TryGetValue(normalized, out var loaded)) return loaded;

            var isKnown = (IsManagedPath(normalized) && !IsInternalStateDirectory(normalized)) ||
                          _externalRoots.Contains(normalized);
            if (!isKnown) return null;

            return LoadWorkspaceLocked(normalized, label: null, editorWorkspaceId: null, recordExternal: false);
        }
    }

    /// <summary>Gets an existing workspace mapped to an editor workspace identity, or creates a
    /// deterministic managed workspace under <see cref="ManagedRoot" />.</summary>
    internal Workspace GetOrCreateForEditor(string editorWorkspaceId, string? label = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorWorkspaceId);
        var trimmedEditorId = editorWorkspaceId.Trim();
        var effectiveLabel = NormalizeLabel(label, DeriveFallbackLabel(trimmedEditorId));

        Workspace created;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null) return _fixedWorkspace;

            EnsureDiscoveredLocked();
            foreach (var (root, metadata) in _metadataByRoot)
            {
                if (!string.Equals(metadata.EditorWorkspaceId, trimmedEditorId, StringComparison.Ordinal))
                    continue;
                if (!Directory.Exists(root) || IsReparsePoint(root)) continue;

                var workspace = LoadWorkspaceLocked(root, label: null, editorWorkspaceId: null, recordExternal: false);
                if (!string.Equals(metadata.Label, effectiveLabel, StringComparison.Ordinal))
                {
                    var updated = metadata with { Label = effectiveLabel };
                    _metadataByRoot[root] = updated;
                    WriteMetadata(root, updated);
                }

                return workspace;
            }

            var directoryName = BuildDeterministicDirectoryName(trimmedEditorId, effectiveLabel);
            var targetPath = Path.Combine(_managedRoot, directoryName);
            created = LoadWorkspaceLocked(targetPath, effectiveLabel, trimmedEditorId, recordExternal: false);
        }

        WorkspacesChanged?.Invoke();
        return created;
    }

    /// <summary>Creates a new workspace under <see cref="ManagedRoot" /> using the managed naming
    /// strategy.</summary>
    internal Workspace CreateManaged(string? name = null, string? label = null, bool failIfExists = false)
    {
        Workspace created;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null) return _fixedWorkspace;

            EnsureDiscoveredLocked();
            string directoryName;
            string effectiveLabel;
            if (!string.IsNullOrWhiteSpace(name))
            {
                directoryName = ValidateManagedDirectoryName(name);
                effectiveLabel = NormalizeLabel(label, name.Trim());
                var candidate = Path.Combine(_managedRoot, directoryName);
                if (Directory.Exists(candidate) || File.Exists(candidate))
                {
                    if (failIfExists)
                        throw new ArgumentException(
                            $"A workspace named '{directoryName}' already exists under '{_managedRoot}'.",
                            nameof(name));
                    directoryName = AllocateUniqueManagedName(directoryName);
                }
            }
            else
            {
                var baseSlug = string.IsNullOrWhiteSpace(label) ? "workspace" : BuildSlug(label);
                directoryName = AllocateUniqueManagedName(baseSlug);
                effectiveLabel = NormalizeLabel(label, directoryName);
            }

            var targetPath = Path.Combine(_managedRoot, directoryName);
            created = LoadWorkspaceLocked(targetPath, effectiveLabel, editorWorkspaceId: null, recordExternal: false);
        }

        WorkspacesChanged?.Invoke();
        return created;
    }

    /// <summary>Opens an existing workspace or initializes a new one at a manually chosen local
    /// directory path.</summary>
    internal Workspace OpenOrCreateAtPath(
        string rootPath,
        string? label = null,
        string? editorWorkspaceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (!Path.IsPathFullyQualified(rootPath))
            throw new ArgumentException("A manual workspace path must be an absolute path.", nameof(rootPath));

        var normalized = NormalizePath(rootPath);
        var pathRoot = Path.GetPathRoot(normalized);
        if (pathRoot is not null && PathComparer.Equals(NormalizePath(pathRoot), normalized))
            throw new ArgumentException("A filesystem root cannot be used as a workspace home.", nameof(rootPath));

        Workspace opened;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null) return _fixedWorkspace;

            EnsureDiscoveredLocked();
            if (PathComparer.Equals(normalized, _managedRoot))
                throw new ArgumentException(
                    "The managed workspaces prefix directory cannot be opened directly as a single workspace.",
                    nameof(rootPath));

            if (IsStrictlyInside(_managedRoot, normalized))
                throw new ArgumentException(
                    $"The workspace path '{normalized}' encloses the managed workspaces root '{_managedRoot}'.",
                    nameof(rootPath));

            if (IsInternalStateDirectory(normalized))
                throw new ArgumentException(
                    $"The path '{normalized}' is reserved for internal workspace state.",
                    nameof(rootPath));

            if (File.Exists(normalized))
                throw new ArgumentException($"The path '{normalized}' is a file, not a directory.", nameof(rootPath));
            if (Directory.Exists(normalized) && IsReparsePoint(normalized))
                throw new ArgumentException("The workspace home cannot be a symbolic link.", nameof(rootPath));

            var trimmedEditorId = string.IsNullOrWhiteSpace(editorWorkspaceId) ? null : editorWorkspaceId.Trim();
            var fallbackLabel = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : "Workspace";
            var effectiveLabel = string.IsNullOrWhiteSpace(label) ? null : NormalizeLabel(label, fallbackLabel);
            opened = LoadWorkspaceLocked(
                normalized,
                effectiveLabel,
                trimmedEditorId,
                recordExternal: !IsManagedPath(normalized));
        }

        WorkspacesChanged?.Invoke();
        return opened;
    }

    /// <summary>Canonicalizes a persisted workspace root path, mapping a legacy
    /// <c>&lt;DataRoot&gt;/workspaces</c> path to the migrated <c>legacy</c> home when present.</summary>
    internal string? CanonicalizeWorkspaceRoot(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return rootPath;
        if (!Path.IsPathFullyQualified(rootPath)) return rootPath;
        var normalized = NormalizePath(rootPath);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null) return rootPath;
            EnsureDiscoveredLocked();
            if (PathComparer.Equals(normalized, _managedRoot))
            {
                var legacy = Path.Combine(_managedRoot, LegacyWorkspaceDirectoryName);
                if (Directory.Exists(legacy) && !IsReparsePoint(legacy)) return legacy;
            }
        }

        return rootPath;
    }

    /// <summary>Lists every currently available workspace (managed under <see cref="ManagedRoot" />
    /// and manually located external workspaces). Temporarily unavailable external mounts are
    /// skipped without removing their persisted bookmarks.</summary>
    internal IReadOnlyList<(WorkspaceInfo Info, Workspace Workspace)> ListWorkspaces()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null)
                return [(BuildInfoLocked(_managedRoot), _fixedWorkspace)];

            EnsureDiscoveredLocked();
            RefreshManagedDiscoveryLocked();

            var roots = _metadataByRoot.Keys
                .Concat(_externalRoots)
                .Distinct(PathComparer)
                .Where(static root => Directory.Exists(root) && !IsReparsePoint(root))
                .ToArray();
            var results = new List<(WorkspaceInfo Info, Workspace Workspace)>(roots.Length);
            foreach (var root in roots)
            {
                var workspace = LoadWorkspaceLocked(root, label: null, editorWorkspaceId: null, recordExternal: false);
                results.Add((BuildInfoLocked(root), workspace));
            }

            results.Sort(static (left, right) => right.Info.CreatedUtc.CompareTo(left.Info.CreatedUtc));
            return results;
        }
    }

    /// <summary>Returns all currently available workspace root paths for multi-root consumers such as MCP.</summary>
    internal IReadOnlyList<string> ListKnownRoots()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedWorkspace is not null) return [_fixedWorkspace.RootPath];

            EnsureDiscoveredLocked();
            RefreshManagedDiscoveryLocked();
            return _metadataByRoot.Keys
                .Concat(_externalRoots)
                .Distinct(PathComparer)
                .Where(static root => Directory.Exists(root) && !IsReparsePoint(root))
                .OrderBy(static root => root, PathComparer)
                .ToArray();
        }
    }

    internal WorkspaceInfo? TryGetInfo(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;
        var normalized = NormalizePath(rootPath);
        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureDiscoveredLocked();
            return _metadataByRoot.ContainsKey(normalized) ? BuildInfoLocked(normalized) : null;
        }
    }

    /// <summary>Gets or lazily creates the <see cref="SkillCatalog" /> watching one workspace's
    /// <c>.agents/skills</c> plus user and built-in skills.</summary>
    internal SkillCatalog GetSkillCatalog(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var normalized = NormalizePath(workspaceRoot);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedSkillCatalog is not null) return _fixedSkillCatalog;
            if (_skillCatalogs.TryGetValue(normalized, out var existing)) return existing;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(normalized),
                _timeProvider,
                _skillLogger,
                includeBuiltIns: true);
            ApplyPluginSkillsLocked(catalog, normalized);
            _skillCatalogs[normalized] = catalog;
            return catalog;
        }
    }

    /// <summary>Gets a workspace-free skill catalog (user, configured workspace override, plugin,
    /// and built-in skills) for unaddressed queries that have no workspace context.</summary>
    internal SkillCatalog GetSharedSkillCatalog()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_fixedSkillCatalog is not null) return _fixedSkillCatalog;
            if (_sharedSkillCatalog is not null) return _sharedSkillCatalog;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(workspaceRoot: null),
                _timeProvider,
                _skillLogger,
                includeBuiltIns: true);
            ApplyPluginSkillsLocked(catalog, workspaceRoot: null);
            _sharedSkillCatalog = catalog;
            return catalog;
        }
    }

    /// <summary>Gets the authoritative per-workspace <c>permissions.json</c> path: inside
    /// <c>.maieutics/</c> for managed workspaces and isolated under <c>.external-state/</c> for
    /// external manual workspaces so untrusted directories cannot inject permission grants.</summary>
    internal string GetPermissionsProfilePath(string workspaceRoot)
    {
        var normalized = NormalizePath(workspaceRoot);
        if (IsManagedPath(normalized) || string.IsNullOrEmpty(_externalStateRoot))
            return Path.Combine(normalized, WorkspaceHome.StateDirectoryName, PermissionsFileName);
        return Path.Combine(_externalStateRoot, ExternalStateKey(normalized), PermissionsFileName);
    }

    /// <summary>Loads (with mtime/length caching and last-known-good retention on invalid JSON)
    /// the per-workspace <c>permissions.json</c> layer, or null when none exists.</summary>
    internal PermissionLayer? GetWorkspacePermissionsProfile(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return null;
        var normalized = NormalizePath(workspaceRoot);
        var path = GetPermissionsProfilePath(normalized);
        var parentDirectory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDirectory) &&
            Directory.Exists(parentDirectory) &&
            IsReparsePoint(parentDirectory))
            return null;

        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return null;
            if (!File.Exists(path) || IsReparsePoint(path))
            {
                _permissionsProfiles.Remove(normalized);
                return null;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(path);
            }
            catch (IOException)
            {
                return _permissionsProfiles.TryGetValue(normalized, out var existing) ? existing.Layer : null;
            }

            if (_permissionsProfiles.TryGetValue(normalized, out var cached) &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.Length == info.Length)
                return cached.Layer;

            try
            {
                var loaded = PermissionProfileLoader.Load(path, baseDirectory: normalized);
                _permissionsProfiles[normalized] = new CachedPermissionsProfile(info.LastWriteTimeUtc, info.Length, loaded);
                return loaded;
            }
            catch (Exception exception) when (exception is PermissionException or IOException or UnauthorizedAccessException)
            {
                _skillLogger.LogWarning(
                    exception,
                    "The workspace permissions profile '{Path}' failed to load; keeping its last-known-good layer.",
                    path);
                return cached?.Layer;
            }
        }
    }

    public void UpdatePluginSkillContribution(
        string pluginId,
        IReadOnlyList<SkillDescriptor> descriptors,
        string? ownerWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        var normalizedOwner = string.IsNullOrWhiteSpace(ownerWorkspaceRoot)
            ? null
            : NormalizePath(ownerWorkspaceRoot);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            _pluginSkills[pluginId] = (descriptors, normalizedOwner);
            foreach (var (root, catalog) in _skillCatalogs)
            {
                if (normalizedOwner is null || PathComparer.Equals(root, normalizedOwner))
                    catalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    catalog.RemovePluginContribution(pluginId);
            }

            if (_sharedSkillCatalog is not null)
            {
                if (normalizedOwner is null)
                    _sharedSkillCatalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    _sharedSkillCatalog.RemovePluginContribution(pluginId);
            }

            if (_fixedSkillCatalog is not null)
            {
                if (normalizedOwner is null || PathComparer.Equals(_managedRoot, normalizedOwner))
                    _fixedSkillCatalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    _fixedSkillCatalog.RemovePluginContribution(pluginId);
            }
        }
    }

    public void RemovePluginSkillContribution(string pluginId)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (!_pluginSkills.Remove(pluginId)) return;
            foreach (var catalog in SnapshotSkillCatalogsLocked())
                catalog.RemovePluginContribution(pluginId);
        }
    }

    /// <summary>Controls plugin skill contribution visibility host-wide or for one workspace.</summary>
    public void SetPluginContributionsEnabled(bool enabled, string? workspaceRoot = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalized = NormalizePath(workspaceRoot);
                _workspacePluginContributionsEnabled[normalized] = enabled;
                if (_skillCatalogs.TryGetValue(normalized, out var scopedCatalog))
                    scopedCatalog.SetPluginContributionsEnabled(_pluginContributionsEnabled && enabled);
                if (_fixedSkillCatalog is not null && PathComparer.Equals(_managedRoot, normalized))
                    _fixedSkillCatalog.SetPluginContributionsEnabled(_pluginContributionsEnabled && enabled);
                return;
            }

            _pluginContributionsEnabled = enabled;
            foreach (var (root, catalog) in _skillCatalogs)
                catalog.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(root));
            _sharedSkillCatalog?.SetPluginContributionsEnabled(enabled);
            _fixedSkillCatalog?.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(_managedRoot));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            await _disposalCompletion.Task.ConfigureAwait(false);
            return;
        }

        SkillCatalog[] catalogs;
        lock (_gate)
        {
            catalogs = _skillCatalogs.Values
                .Concat(_sharedSkillCatalog is null ? [] : [_sharedSkillCatalog])
                .ToArray();
            _skillCatalogs.Clear();
            _sharedSkillCatalog = null;
        }

        Exception? failure = null;
        try
        {
            await Task.WhenAll(catalogs.Select(static catalog => catalog.DisposeAsync().AsTask()))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is null)
            _disposalCompletion.TrySetResult();
        else
            _disposalCompletion.TrySetException(failure);

        await _disposalCompletion.Task.ConfigureAwait(false);
    }

    internal static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private IEnumerable<(SkillSource Source, string RootDirectory)> ComposeSkillRoots(string? workspaceRoot)
    {
        if (!_skillsOptions.Enabled) yield break;

        if (_skillsOptions.WorkspaceRoot is { Length: > 0 } configuredWorkspace)
            yield return (SkillSource.Workspace, configuredWorkspace);
        else if (!string.IsNullOrWhiteSpace(workspaceRoot))
            yield return (SkillSource.Workspace, Path.Combine(workspaceRoot, ".agents", "skills"));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_skillsOptions.UserRoot is { Length: > 0 } userConfigured)
            yield return (SkillSource.User, userConfigured);
        else if (!string.IsNullOrWhiteSpace(userProfile))
            yield return (SkillSource.User, Path.Combine(userProfile, ".agents", "skills"));
    }

    private void ApplyPluginSkillsLocked(SkillCatalog catalog, string? workspaceRoot)
    {
        catalog.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(workspaceRoot));
        foreach (var (pluginId, (descriptors, ownerWorkspaceRoot)) in _pluginSkills)
        {
            if (ownerWorkspaceRoot is null ||
                (workspaceRoot is not null && PathComparer.Equals(workspaceRoot, ownerWorkspaceRoot)))
                catalog.UpdatePluginContribution(pluginId, descriptors);
        }
    }

    private bool IsPluginEnabledForWorkspaceLocked(string? workspaceRoot)
    {
        if (!_pluginContributionsEnabled) return false;
        if (workspaceRoot is null) return true;
        return !_workspacePluginContributionsEnabled.TryGetValue(workspaceRoot, out var enabled) || enabled;
    }

    private SkillCatalog[] SnapshotSkillCatalogsLocked()
    {
        var list = new List<SkillCatalog>(_skillCatalogs.Count + 2);
        list.AddRange(_skillCatalogs.Values);
        if (_sharedSkillCatalog is not null) list.Add(_sharedSkillCatalog);
        if (_fixedSkillCatalog is not null) list.Add(_fixedSkillCatalog);
        return list.ToArray();
    }

    private void EnsureDiscoveredLocked()
    {
        if (_discovered) return;
        _discovered = true;

        Directory.CreateDirectory(_managedRoot);
        if (IsReparsePoint(_managedRoot))
            throw new InvalidOperationException(
                $"The managed workspaces directory '{_managedRoot}' cannot be a symbolic link.");

        MigrateLegacySingleWorkspaceLocked();
        RefreshManagedDiscoveryLocked();
        LoadExternalLocationsLocked();
    }

    /// <summary>Migrates a legacy single-workspace <c>&lt;DataRoot&gt;/workspaces</c> layout
    /// (which placed <c>projects/</c>, <c>scratch/</c>, and <c>.maieutics/</c> directly in the
    /// container root) into <c>&lt;DataRoot&gt;/workspaces/legacy/</c> via a resumable staging
    /// directory and atomic rename so interrupted migrations resume cleanly without splitting data.</summary>
    private void MigrateLegacySingleWorkspaceLocked()
    {
        var legacyTarget = Path.Combine(_managedRoot, LegacyWorkspaceDirectoryName);
        var staging = Path.Combine(_managedRoot, LegacyMigrationStagingDirectoryName);
        var hasLegacyEntries = LooksLikeWorkspaceHome(_managedRoot);
        var hasStaging = Directory.Exists(staging);
        if (!hasLegacyEntries && !hasStaging) return;

        Directory.CreateDirectory(staging);
        foreach (var entry in Directory.EnumerateFileSystemEntries(_managedRoot))
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, LegacyWorkspaceDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, LegacyMigrationStagingDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, LocationsFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ExternalStateDirectoryName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (Directory.Exists(entry) &&
                !IsReparsePoint(entry) &&
                !string.Equals(name, WorkspaceHome.StateDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, WorkspaceHome.ProjectsDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, WorkspaceHome.ScratchDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                LooksLikeWorkspaceHome(entry))
                continue;

            MoveEntryResumable(entry, Path.Combine(staging, name));
        }

        var stagingMetadataPath = Path.Combine(staging, WorkspaceHome.StateDirectoryName, MetadataFileName);
        var metadata = ReadMetadataFromFileOrDefault(stagingMetadataPath, staging) with { Label = "Legacy Workspace" };
        WriteMetadataToFile(stagingMetadataPath, metadata);

        if (!Directory.Exists(legacyTarget) && !File.Exists(legacyTarget))
        {
            Directory.Move(staging, legacyTarget);
        }
        else if (Directory.Exists(legacyTarget) && !IsReparsePoint(legacyTarget))
        {
            MergeDirectoryResumable(staging, legacyTarget);
            Directory.Delete(staging, recursive: false);
        }
    }

    private static void MoveEntryResumable(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            if (IsReparsePoint(source))
            {
                if (!Directory.Exists(destination) && !File.Exists(destination))
                    Directory.Move(source, destination);
                return;
            }

            if (!Directory.Exists(destination) && !File.Exists(destination))
            {
                Directory.Move(source, destination);
                return;
            }

            if (Directory.Exists(destination) && !IsReparsePoint(destination))
            {
                MergeDirectoryResumable(source, destination);
                Directory.Delete(source, recursive: false);
            }

            return;
        }

        if (!File.Exists(destination) && !Directory.Exists(destination))
            File.Move(source, destination);
    }

    private static void MergeDirectoryResumable(string sourceDir, string destinationDir)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
            MoveEntryResumable(entry, Path.Combine(destinationDir, Path.GetFileName(entry)));
    }

    private void RefreshManagedDiscoveryLocked()
    {
        if (!Directory.Exists(_managedRoot)) return;
        foreach (var entry in new DirectoryInfo(_managedRoot).EnumerateDirectories(
                     "*",
                     new EnumerationOptions
                     {
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint
                     }))
        {
            if (entry.Name.StartsWith('.')) continue;
            var full = NormalizePath(entry.FullName);
            if (!LooksLikeWorkspaceHome(full)) continue;
            if (!_metadataByRoot.ContainsKey(full))
                _metadataByRoot[full] = ReadMetadataOrDefault(full);
        }
    }

    private void LoadExternalLocationsLocked()
    {
        if (string.IsNullOrEmpty(_locationsPath) || !File.Exists(_locationsPath)) return;
        try
        {
            var document = JsonSerializer.Deserialize(
                File.ReadAllBytes(_locationsPath),
                WorkspaceRegistryJsonContext.Default.WorkspaceLocationsDocument);
            if (document?.ExternalRoots is null) return;
            foreach (var raw in document.ExternalRoots)
            {
                if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) continue;
                var normalized = NormalizePath(raw);
                if (PathComparer.Equals(normalized, _managedRoot) || IsManagedPath(normalized)) continue;
                _externalRoots.Add(normalized);
                if (!_metadataByRoot.ContainsKey(normalized))
                    _metadataByRoot[normalized] = ReadMetadataOrDefault(normalized);
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable bookmark files; valid workspaces remain accessible by direct path.
        }
    }

    private Workspace LoadWorkspaceLocked(
        string rootPath,
        string? label,
        string? editorWorkspaceId,
        bool recordExternal)
    {
        var normalized = NormalizePath(rootPath);
        EnsureNoWorkspaceNestingLocked(normalized);

        var isManaged = IsManagedPath(normalized);
        var alreadyKnownExternal = !isManaged && _externalRoots.Contains(normalized);

        if (!_loadedWorkspaces.TryGetValue(normalized, out var workspace))
        {
            // External manual workspaces never trust .maieutics/registry.json from inside
            // arbitrary user directories; their authoritative link registry lives under DataRoot.
            var registryPath = isManaged ? null : ExternalRegistryPath(normalized);
            var home = WorkspaceHome.EnsureDirectory(normalized, registryPath);
            workspace = Workspace.Create(home);
            _loadedWorkspaces[normalized] = workspace;
        }

        // External manual workspaces store all kernel-trusted metadata and link registries
        // under DataRoot/.external-state, never trusting .maieutics/ inside the external directory.
        WorkspaceMetadata existing;
        if (_metadataByRoot.TryGetValue(normalized, out var known))
        {
            existing = known;
        }
        else if (isManaged || alreadyKnownExternal)
        {
            existing = ReadMetadataOrDefault(normalized);
        }
        else
        {
            var leaf = Path.GetFileName(normalized);
            existing = new WorkspaceMetadata(
                string.IsNullOrWhiteSpace(leaf) ? "Workspace" : leaf,
                null,
                DateTimeOffset.UtcNow);
        }

        var updatedLabel = label ?? existing.Label;
        var updatedEditorId = editorWorkspaceId ?? existing.EditorWorkspaceId;
        var metadata = existing with { Label = updatedLabel, EditorWorkspaceId = updatedEditorId };
        if (!_metadataByRoot.ContainsKey(normalized) || metadata != existing ||
            !File.Exists(MetadataPath(normalized)))
        {
            _metadataByRoot[normalized] = metadata;
            WriteMetadata(normalized, metadata);
        }

        if (recordExternal && _externalRoots.Add(normalized))
            PersistExternalLocationsLocked();

        return workspace;
    }

    private string ExternalStateKey(string normalizedRoot) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot)));

    private string ExternalRegistryPath(string normalizedRoot) =>
        Path.Combine(_externalStateRoot, ExternalStateKey(normalizedRoot), "registry.json");

    private bool IsInternalStateDirectory(string normalizedPath) =>
        (!string.IsNullOrEmpty(_externalStateRoot) &&
         (PathComparer.Equals(normalizedPath, _externalStateRoot) ||
          IsStrictlyInside(normalizedPath, _externalStateRoot))) ||
        PathComparer.Equals(normalizedPath, Path.Combine(_managedRoot, LegacyMigrationStagingDirectoryName)) ||
        IsStrictlyInside(normalizedPath, Path.Combine(_managedRoot, LegacyMigrationStagingDirectoryName));

    private void EnsureNoWorkspaceNestingLocked(string candidate)
    {
        foreach (var existing in _metadataByRoot.Keys.Concat(_externalRoots).Distinct(PathComparer))
        {
            if (PathComparer.Equals(existing, candidate)) continue;
            if (!Directory.Exists(existing) || IsReparsePoint(existing)) continue;
            if (IsStrictlyInside(candidate, existing) || IsStrictlyInside(existing, candidate))
                throw new ArgumentException(
                    $"The workspace path '{candidate}' overlaps existing workspace '{existing}'.",
                    nameof(candidate));
        }
    }

    private static bool IsStrictlyInside(string candidate, string ancestor)
    {
        var relative = Path.GetRelativePath(ancestor, candidate);
        if (relative.Length == 0 || relative == "." || Path.IsPathRooted(relative)) return false;
        return relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private WorkspaceInfo BuildInfoLocked(string rootPath)
    {
        var metadata = _metadataByRoot.TryGetValue(rootPath, out var existing)
            ? existing
            : ReadMetadataOrDefault(rootPath);
        var fallback = Path.GetFileName(rootPath) is { Length: > 0 } leaf ? leaf : rootPath;
        return new WorkspaceInfo(
            rootPath,
            NormalizeLabel(metadata.Label, fallback),
            IsManagedPath(rootPath),
            metadata.EditorWorkspaceId,
            metadata.CreatedUtc);
    }

    private void PersistExternalLocationsLocked()
    {
        if (string.IsNullOrEmpty(_locationsPath)) return;
        Directory.CreateDirectory(_managedRoot);
        var document = new WorkspaceLocationsDocument(
            CurrentLocationsVersion,
            [.. _externalRoots.OrderBy(static root => root, PathComparer)]);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            document,
            WorkspaceRegistryJsonContext.Default.WorkspaceLocationsDocument);
        AtomicWrite(_locationsPath, json);
    }

    private string MetadataPath(string workspaceRoot)
    {
        var normalized = NormalizePath(workspaceRoot);
        if (IsManagedPath(normalized) || string.IsNullOrEmpty(_externalStateRoot))
            return Path.Combine(normalized, WorkspaceHome.StateDirectoryName, MetadataFileName);
        return Path.Combine(_externalStateRoot, ExternalStateKey(normalized), MetadataFileName);
    }

    private WorkspaceMetadata ReadMetadataOrDefault(string workspaceRoot) =>
        ReadMetadataFromFileOrDefault(MetadataPath(workspaceRoot), workspaceRoot);

    private static WorkspaceMetadata ReadMetadataFromFileOrDefault(string path, string workspaceRoot)
    {
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize(
                        File.ReadAllBytes(path),
                        WorkspaceRegistryJsonContext.Default.WorkspaceMetadata) is { } parsed)
                    return parsed;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        var leaf = Path.GetFileName(workspaceRoot);
        var created = Directory.Exists(workspaceRoot)
            ? new DateTimeOffset(Directory.GetCreationTimeUtc(workspaceRoot), TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        return new WorkspaceMetadata(string.IsNullOrWhiteSpace(leaf) ? "Workspace" : leaf, null, created);
    }

    private void WriteMetadata(string workspaceRoot, WorkspaceMetadata metadata) =>
        WriteMetadataToFile(MetadataPath(workspaceRoot), metadata);

    private static void WriteMetadataToFile(string path, WorkspaceMetadata metadata)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            if (IsReparsePoint(directory))
                throw new ArgumentException(
                    $"The workspace metadata directory '{directory}' cannot be a symbolic link.");
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(
            metadata,
            WorkspaceRegistryJsonContext.Default.WorkspaceMetadata);
        AtomicWrite(path, json);
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static bool LooksLikeWorkspaceHome(string directory) =>
        Directory.Exists(Path.Combine(directory, WorkspaceHome.StateDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ProjectsDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ScratchDirectoryName));

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private string AllocateUniqueManagedName(string baseSlug)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            var candidate = $"{baseSlug}-{suffix}";
            var full = Path.Combine(_managedRoot, candidate);
            if (!Directory.Exists(full) && !File.Exists(full)) return candidate;
        }

        return $"{baseSlug}-{Guid.NewGuid():N}";
    }

    internal static string BuildDeterministicDirectoryName(string editorWorkspaceId, string? label)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(editorWorkspaceId)))[..8];
        var slug = BuildSlug(label);
        return $"{slug}-{hash}";
    }

    private static string BuildSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "workspace";
        var builder = new StringBuilder(Math.Min(value.Length, MaximumSlugLength));
        var lastDash = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                lastDash = false;
            }
            else if (!lastDash && builder.Length > 0)
            {
                builder.Append('-');
                lastDash = true;
            }

            if (builder.Length >= MaximumSlugLength) break;
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length > 0 ? slug : "workspace";
    }

    private static string ValidateManagedDirectoryName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 ||
            trimmed.StartsWith('.') ||
            string.Equals(trimmed, LocationsFileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, WorkspaceHome.ProjectsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, WorkspaceHome.ScratchDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains('/') || trimmed.Contains('\\') ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"Invalid workspace name '{name}'.", nameof(name));
        return trimmed;
    }

    private static string DeriveFallbackLabel(string editorWorkspaceId)
    {
        var separator = editorWorkspaceId.IndexOf(':');
        var body = separator >= 0 ? editorWorkspaceId[(separator + 1)..] : editorWorkspaceId;
        var leaf = Path.GetFileName(body.TrimEnd('/', '\\'));
        return string.IsNullOrWhiteSpace(leaf) ? "Workspace" : leaf;
    }

    private static string NormalizeLabel(string? label, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label)) return fallback;
        var trimmed = label.Trim();
        return trimmed.Length <= MaximumLabelLength ? trimmed : trimmed[..MaximumLabelLength];
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
}
