using Maieutics.Execution;
using Microsoft.Extensions.Logging;

namespace Maieutics.Permissions;

/// <summary>
///     Loads and caches per-workspace <c>permissions.json</c> layers from each workspace's
///     authoritative state location (managed <c>.maieutics/permissions.json</c>, external
///     <c>.external-state/&lt;hash&gt;/permissions.json</c>), retaining the last-known-good
///     layer when an edited file is temporarily unreadable or invalid.
/// </summary>
internal sealed class WorkspacePermissionProfileStore(
    WorkspaceRegistry workspaces,
    ILogger<WorkspacePermissionProfileStore> logger)
{
    private static StringComparer PathComparer => WorkspacePaths.PathComparer;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, CachedProfile> _cache = new(PathComparer);

    private sealed record FileStamp(string Path, DateTime LastWriteUtc, long Length);

    private sealed record CachedProfile(DateTime LastWriteUtc, long Length, FileStamp[] DependencyStamps, PermissionLayer? Layer);

    internal PermissionLayer? GetProfile(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return null;
        var normalized = WorkspacePaths.Normalize(workspaceRoot);
        var path = workspaces.GetPermissionsProfilePath(normalized);
        var parentDirectory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDirectory) &&
            Directory.Exists(parentDirectory) &&
            WorkspacePaths.IsReparsePoint(parentDirectory))
            return null;

        lock (_gate)
        {
            if (!File.Exists(path) || WorkspacePaths.IsReparsePoint(path))
            {
                _cache.Remove(normalized);
                return null;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(path);
            }
            catch (IOException)
            {
                return _cache.TryGetValue(normalized, out var existing) ? existing.Layer : null;
            }

            if (_cache.TryGetValue(normalized, out var cached) &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.Length == info.Length &&
                DependenciesUnchanged(cached.DependencyStamps))
                return cached.Layer;

            try
            {
                var loaded = PermissionProfileLoader.Load(path, baseDirectory: normalized);
                var stamps = CaptureDependencyStamps(loaded.Dependencies);
                _cache[normalized] = new CachedProfile(info.LastWriteTimeUtc, info.Length, stamps, loaded);
                return loaded;
            }
            catch (Exception exception) when (exception is PermissionException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    exception,
                    "The workspace permissions profile '{Path}' failed to load; keeping its last-known-good layer.",
                    path);
                return cached?.Layer;
            }
        }
    }

    private static FileStamp[] CaptureDependencyStamps(IReadOnlyList<string> dependencies)
    {
        if (dependencies.Count == 0) return [];
        var stamps = new FileStamp[dependencies.Count];
        for (var i = 0; i < dependencies.Count; i++)
        {
            var depInfo = new FileInfo(dependencies[i]);
            stamps[i] = new FileStamp(dependencies[i], depInfo.LastWriteTimeUtc, depInfo.Exists ? depInfo.Length : -1);
        }
        return stamps;
    }

    private static bool DependenciesUnchanged(FileStamp[] stamps)
    {
        foreach (var stamp in stamps)
        {
            try
            {
                if (!File.Exists(stamp.Path) || WorkspacePaths.IsReparsePoint(stamp.Path)) return false;
                var info = new FileInfo(stamp.Path);
                if (info.LastWriteTimeUtc != stamp.LastWriteUtc || info.Length != stamp.Length) return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        return true;
    }
}
