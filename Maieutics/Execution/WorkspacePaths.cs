using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Execution;

/// <summary>Shared canonical path normalization, containment, symlink checks, and deterministic
/// cross-platform path keys for workspace registries, permissions, skills, and plugins.</summary>
internal static class WorkspacePaths
{
    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool Equals(string? left, string? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return PathComparer.Equals(Normalize(left), Normalize(right));
    }

    /// <summary>Produces a deterministic lowercase SHA-256 hex key for <paramref name="path" />,
    /// case-folding on Windows so equivalent spellings map to the same state key.</summary>
    internal static string HashKey(string path)
    {
        var normalized = Normalize(path);
        var canonical = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool IsStrictlyInside(string candidate, string ancestor)
    {
        var relative = Path.GetRelativePath(ancestor, candidate);
        if (relative.Length == 0 || relative == "." || Path.IsPathRooted(relative)) return false;
        return relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal static bool IsSameOrInside(string candidate, string root) =>
        string.Equals(candidate, root, PathComparison) || IsStrictlyInside(candidate, root);
}
