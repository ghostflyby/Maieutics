using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Execution;

/// <summary>Shared canonical path normalization, containment, symlink checks, and deterministic
/// cross-platform path keys for workspace registries, permissions, skills, and plugins.</summary>
internal static class WorkspacePaths
{
    private const int MaximumSymlinkDepth = 32;

    /// <summary>Windows and macOS default filesystems are case-insensitive; Linux is
    /// case-sensitive.</summary>
    internal static bool IsCaseInsensitive =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    internal static StringComparison PathComparison =>
        IsCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static StringComparer PathComparer =>
        IsCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Returns the canonical absolute path with trailing separators removed and any
    /// symlinked ancestor directories resolved to their real target, while keeping the final
    /// leaf component un-dereferenced so callers can still reject a symbolic link at the
    /// workspace root itself.</summary>
    internal static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent)) return full;

        var leaf = Path.GetFileName(full);
        if (string.IsNullOrEmpty(leaf)) return full;

        var canonicalParent = ResolveAncestorRealPath(parent);
        return Path.TrimEndingDirectorySeparator(Path.Combine(canonicalParent, leaf));
    }

    internal static bool Equals(string? left, string? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (PathComparer.Equals(left, right)) return true;
        return PathComparer.Equals(Normalize(left), Normalize(right));
    }

    /// <summary>Produces a deterministic lowercase SHA-256 hex key for <paramref name="path" />,
    /// resolving symlinked ancestors and case-folding on case-insensitive platforms so
    /// equivalent spellings map to the same state key.</summary>
    internal static string HashKey(string path)
    {
        var normalized = Normalize(path);
        var canonical = IsCaseInsensitive ? normalized.ToUpperInvariant() : normalized;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool IsStrictlyInside(string candidate, string ancestor)
    {
        var candidateFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var ancestorFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor));
        if (PathComparer.Equals(candidateFull, ancestorFull)) return false;
        var prefix = ancestorFull.EndsWith(Path.DirectorySeparatorChar)
            ? ancestorFull
            : ancestorFull + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(prefix, PathComparison);
    }

    internal static bool IsSameOrInside(string candidate, string root) =>
        string.Equals(candidate, root, PathComparison) || IsStrictlyInside(candidate, root);

    private static string ResolveAncestorRealPath(string directory)
    {
        try
        {
            var pending = new Stack<string>();
            var cursor = Path.TrimEndingDirectorySeparator(directory);
            while (!Directory.Exists(cursor))
            {
                var parent = Path.GetDirectoryName(cursor);
                var name = Path.GetFileName(cursor);
                if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
                    return directory;
                pending.Push(name);
                cursor = Path.TrimEndingDirectorySeparator(parent);
            }

            var resolved = ResolveExistingDirectorySymlinks(cursor, MaximumSymlinkDepth);
            while (pending.Count > 0)
                resolved = Path.Combine(resolved, pending.Pop());

            return Path.TrimEndingDirectorySeparator(resolved);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return directory;
        }
    }

    private static string ResolveExistingDirectorySymlinks(string directory, int remainingDepth)
    {
        if (remainingDepth <= 0) return directory;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return full;
        if (full.Length <= root.Length) return full;

        var remainder = full[root.Length..];
        var components = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var index = 0; index < components.Length; index++)
        {
            var next = Path.Combine(current, components[index]);
            var info = new DirectoryInfo(next);
            if (info.LinkTarget is not { } linkTarget)
            {
                current = next;
                continue;
            }

            var target = Path.GetFullPath(Path.IsPathRooted(linkTarget)
                ? linkTarget
                : Path.Combine(current, linkTarget));
            var rest = components[(index + 1)..];
            var combined = rest.Length == 0
                ? Path.TrimEndingDirectorySeparator(target)
                : Path.Combine([target, .. rest]);
            return ResolveExistingDirectorySymlinks(combined, remainingDepth - 1);
        }

        return Path.TrimEndingDirectorySeparator(current);
    }
}
