using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
///     and manually chosen workspace locations anywhere on disk, isolating external workspace
///     kernel state (metadata, link registries, permissions, and plugins) under
///     <c>.external-state/&lt;sha256&gt;/</c>.
/// </summary>
internal sealed class WorkspaceRegistry(ApplicationPaths paths)
{
    internal const string MetadataFileName = "workspace.json";
    internal const string LocationsFileName = "locations.json";
    internal const string PermissionsFileName = "permissions.json";
    internal const string LegacyWorkspaceDirectoryName = "legacy";
    internal const string ExternalStateDirectoryName = ".external-state";
    private const int CurrentLocationsVersion = 1;
    private const int MaximumSlugLength = 32;
    private const int MaximumLabelLength = 200;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private readonly string _managedRoot = NormalizePath(Path.Combine(paths.DataRoot, "workspaces"));
    private readonly string _locationsPath = Path.Combine(NormalizePath(Path.Combine(paths.DataRoot, "workspaces")), LocationsFileName);
    private readonly string _externalStateRoot = Path.Combine(NormalizePath(Path.Combine(paths.DataRoot, "workspaces")), ExternalStateDirectoryName);
    private readonly Workspace? _fixedWorkspace;
    private readonly Dictionary<string, Workspace> _loadedWorkspaces = new(PathComparer);
    private readonly Dictionary<string, WorkspaceMetadata> _metadataByRoot = new(PathComparer);
    private readonly HashSet<string> _externalRoots = new(PathComparer);

    private bool _discovered;

    private WorkspaceRegistry(Workspace fixedWorkspace)
        : this(new ApplicationPaths(NormalizePath(fixedWorkspace.RootPath), string.Empty, null, string.Empty))
    {
        _fixedWorkspace = fixedWorkspace;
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

    internal static WorkspaceRegistry Fixed(Workspace workspace) => new(workspace);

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

        if (_fixedWorkspace is not null)
            return PathComparer.Equals(normalized, _managedRoot) ? _fixedWorkspace : null;

        lock (_gate)
        {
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

        if (_fixedWorkspace is not null) return _fixedWorkspace;

        Workspace created;
        lock (_gate)
        {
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
        if (_fixedWorkspace is not null) return _fixedWorkspace;

        Workspace created;
        lock (_gate)
        {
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

        if (_fixedWorkspace is not null) return _fixedWorkspace;

        Workspace opened;
        lock (_gate)
        {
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
        if (_fixedWorkspace is not null) return rootPath;

        lock (_gate)
        {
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
        if (_fixedWorkspace is { } fixedWorkspace)
        {
            lock (_gate)
                return [(BuildInfoLocked(_managedRoot), fixedWorkspace)];
        }

        lock (_gate)
        {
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
        if (_fixedWorkspace is { } fixedWorkspace) return [fixedWorkspace.RootPath];

        lock (_gate)
        {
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
            EnsureDiscoveredLocked();
            return _metadataByRoot.ContainsKey(normalized) ? BuildInfoLocked(normalized) : null;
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

    internal static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool PathsEqual(string left, string right) =>
        PathComparer.Equals(NormalizePath(left), NormalizePath(right));

    private void EnsureDiscoveredLocked()
    {
        if (_discovered) return;
        _discovered = true;

        Directory.CreateDirectory(_managedRoot);
        if (IsReparsePoint(_managedRoot))
            throw new InvalidOperationException(
                $"The managed workspaces directory '{_managedRoot}' cannot be a symbolic link.");

        LegacyWorkspaceMigrator.MigrateIfNeeded(
            _managedRoot,
            ReadMetadataFromFileOrDefault,
            WriteMetadataToFile);
        RefreshManagedDiscoveryLocked();
        LoadExternalLocationsLocked();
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
        PathComparer.Equals(normalizedPath, Path.Combine(_managedRoot, LegacyWorkspaceMigrator.StagingDirectoryName)) ||
        IsStrictlyInside(normalizedPath, Path.Combine(_managedRoot, LegacyWorkspaceMigrator.StagingDirectoryName));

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

    internal static bool LooksLikeWorkspaceHome(string directory) =>
        Directory.Exists(Path.Combine(directory, WorkspaceHome.StateDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ProjectsDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ScratchDirectoryName));

    internal static bool IsReparsePoint(string path) =>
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
}
