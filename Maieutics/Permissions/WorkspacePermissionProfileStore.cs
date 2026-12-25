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
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, CachedProfile> _cache = new(PathComparer);

    private sealed record CachedProfile(DateTime LastWriteUtc, long Length, PermissionLayer? Layer);

    internal PermissionLayer? GetProfile(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return null;
        var normalized = WorkspaceRegistry.NormalizePath(workspaceRoot);
        var path = workspaces.GetPermissionsProfilePath(normalized);
        var parentDirectory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDirectory) &&
            Directory.Exists(parentDirectory) &&
            WorkspaceRegistry.IsReparsePoint(parentDirectory))
            return null;

        lock (_gate)
        {
            if (!File.Exists(path) || WorkspaceRegistry.IsReparsePoint(path))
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
                cached.Length == info.Length)
                return cached.Layer;

            try
            {
                var loaded = PermissionProfileLoader.Load(path, baseDirectory: normalized);
                _cache[normalized] = new CachedProfile(info.LastWriteTimeUtc, info.Length, loaded);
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
}
