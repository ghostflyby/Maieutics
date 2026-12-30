using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Processes;

namespace Maieutics.DenoExecution;

/// <summary>Resolves one permission request from an internal Deno child against its effective
/// policy. Semantics (ADR 0018 §9): an exact allow match grants; an exact deny match denies with the
/// policy reason; everything else denies by default — unsolicited requests never escalate and the
/// broker never prompts. Deny-wins follows the store's overlay rule.</summary>
internal static class DenoPermissionResolver
{
    // Deno sends the literal "<TMP>" sentinel for Deno.makeTempFile / Deno.makeTempDir when no
    // explicit dir is supplied; resolve it against the platform system temp roots rather than
    // treating it as a relative file name inside the working directory.
    private const string DenoTempSentinel = "<TMP>";

    internal static bool NeedsWorkingDirectory(string permission, string? value)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(value, DenoTempSentinel, StringComparison.Ordinal))
            return false;
        var kind = ParseKind(permission);
        return kind is { } parsed && IsPathRequest(parsed, value) && IsRelativePath(value);
    }

    internal static DenoBrokerDecision Resolve(
        EffectivePolicy policy,
        string permission,
        string value,
        string? liveWorkingDirectory = null)
    {
        var kind = ParseKind(permission);
        if (kind is null)
            return DenoBrokerDecision.Deny($"Unknown permission kind '{permission}'.");

        var rules = policy.For(kind.Value);
        if (rules.DenyAll)
            return DenoBrokerDecision.Deny(DenyReason(kind.Value, value));

        if (!IsPathRequest(kind.Value, value))
        {
            if (MatchesAny(kind.Value, rules.Deny, value))
                return DenoBrokerDecision.Deny(DenyReason(kind.Value, value));
            if (MatchesAny(kind.Value, rules.Allow, value) || rules.AllowAll)
                return DenoBrokerDecision.Allow();
            return DenoBrokerDecision.Deny(DenyReason(kind.Value, value));
        }

        var candidates = BuildPathCandidates(value, policy.WorkingDirectory, liveWorkingDirectory);
        if (rules.Deny.Count > 0)
        {
            var denyPatterns = ExpandDenyPatterns(rules.Deny);
            foreach (var candidate in BuildDenyCandidates(candidates))
            {
                if (MatchesAny(kind.Value, denyPatterns, candidate))
                    return DenoBrokerDecision.Deny(DenyReason(kind.Value, value));
            }
        }

        if (rules.AllowAll)
            return DenoBrokerDecision.Allow();

        var allowPatterns = ExpandAllowPatterns(rules.Allow);
        foreach (var candidate in candidates)
        {
            if (MatchesAny(kind.Value, allowPatterns, candidate))
                return DenoBrokerDecision.Allow();
        }

        return DenoBrokerDecision.Deny(DenyReason(kind.Value, value));
    }

    private static bool IsPathRequest(PermissionKind kind, string value)
    {
        if (value.Length == 0) return false;
        return kind switch
        {
            PermissionKind.Read or PermissionKind.Write or PermissionKind.Ffi => true,
            PermissionKind.Run => value is "." or ".." ||
                                  value.IndexOf('/') >= 0 ||
                                  value.IndexOf('\\') >= 0,
            _ => false
        };
    }

    private static bool IsRelativePath(string value)
    {
        return OperatingSystem.IsWindows()
            ? !Path.IsPathRooted(value)
            : value[0] != '/';
    }

    private static List<string> BuildPathCandidates(
        string value,
        string? registeredWorkingDirectory,
        string? liveWorkingDirectory)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var candidates = new List<string>(4);

        var normalizedValue = NormalizeWindowsExtendedPrefix(value);
        if (string.Equals(normalizedValue, DenoTempSentinel, StringComparison.Ordinal))
        {
            foreach (var tempPath in WorkspacePermissionSurface.SystemTempPaths())
                AddWithMacTempAlias(candidates, tempPath, comparison);
            return candidates;
        }

        if (!IsRelativePath(normalizedValue))
        {
            AddPathCandidate(candidates, normalizedValue, comparison);
            return candidates;
        }

        if (!string.IsNullOrWhiteSpace(liveWorkingDirectory))
        {
            var normalizedLive = Path.TrimEndingDirectorySeparator(NormalizeWindowsExtendedPrefix(liveWorkingDirectory));
            AddPathCandidate(candidates, CombineAnchored(normalizedLive, normalizedValue), comparison);

            // When the child has not chdir'd outside the registered working directory, also check
            // the logical working-directory spelling so policies authored against a symlinked
            // ancestor (for example macOS /var -> /private/var) match the live vnode cwd.
            if (!string.IsNullOrWhiteSpace(registeredWorkingDirectory))
            {
                var normalizedRegistered = Path.TrimEndingDirectorySeparator(NormalizeWindowsExtendedPrefix(registeredWorkingDirectory));
                var physicalRegistered = PolicyProcessSandboxPolicy.ResolveRealPath(normalizedRegistered)
                                         ?? normalizedRegistered;
                if (string.Equals(normalizedLive, physicalRegistered, comparison) ||
                    string.Equals(normalizedLive, normalizedRegistered, comparison))
                {
                    AddPathCandidate(candidates, CombineAnchored(normalizedRegistered, normalizedValue), comparison);
                }
                else if (IsStrictlyInside(physicalRegistered, normalizedLive, comparison))
                {
                    var relative = Path.GetRelativePath(physicalRegistered, normalizedLive);
                    var logicalLive = Path.Combine(normalizedRegistered, relative);
                    AddPathCandidate(candidates, CombineAnchored(logicalLive, normalizedValue), comparison);
                }
            }

            return candidates;
        }

        if (!string.IsNullOrWhiteSpace(registeredWorkingDirectory))
        {
            var normalizedRegistered = Path.TrimEndingDirectorySeparator(NormalizeWindowsExtendedPrefix(registeredWorkingDirectory));
            AddPathCandidate(candidates, CombineAnchored(normalizedRegistered, normalizedValue), comparison);
            return candidates;
        }

        AddPathCandidate(candidates, normalizedValue, comparison);
        return candidates;
    }

    private static List<string> BuildDenyCandidates(IReadOnlyList<string> candidates)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var expanded = new List<string>(candidates.Count * 2);
        foreach (var candidate in candidates)
        {
            AddWithMacTempAlias(expanded, candidate, comparison);
            if (!IsRelativePath(candidate) &&
                ResolveRealPathOrExistingAncestor(candidate) is { } physical)
            {
                AddWithMacTempAlias(expanded, physical, comparison);
            }
        }

        return expanded;
    }

    private static List<string> ExpandAllowPatterns(IReadOnlyList<string> patterns)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var expanded = new List<string>(patterns.Count * 2);
        foreach (var pattern in patterns)
        {
            if (pattern.Length == 0) continue;
            AddWithMacTempAlias(expanded, pattern, comparison);
            // Expand ancestor symlinks (for example macOS /var -> /private/var) so live OS
            // working directories reported as physical vnode paths match grants authored with
            // lexical paths, while refusing to expand a symlink at the grant's own leaf.
            if (!IsRelativePath(pattern) &&
                !IsLeafLink(pattern) &&
                TryResolveCanonicalPath(pattern) is { Length: > 0 } physical)
            {
                AddWithMacTempAlias(expanded, Path.TrimEndingDirectorySeparator(physical), comparison);
            }
        }

        return expanded;
    }

    private static bool IsLeafLink(string path)
    {
        try
        {
            var trimmed = Path.TrimEndingDirectorySeparator(path);
            if (trimmed.Length == 0) return false;
            var info = new FileInfo(trimmed);
            if (info.LinkTarget is not null) return true;
            if (info.Exists || Directory.Exists(trimmed))
                return (File.GetAttributes(trimmed) & FileAttributes.ReparsePoint) != 0;
            return false;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static List<string> ExpandDenyPatterns(IReadOnlyList<string> patterns)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var expanded = new List<string>(patterns.Count * 2);
        foreach (var pattern in patterns)
        {
            if (pattern.Length == 0) continue;
            AddWithMacTempAlias(expanded, pattern, comparison);
            if (!IsRelativePath(pattern) &&
                ResolveRealPathOrExistingAncestor(pattern) is { } physical)
            {
                AddWithMacTempAlias(expanded, physical, comparison);
            }
        }

        return expanded;
    }

    private static string CombineAnchored(string baseDirectory, string relativePath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(baseDirectory);
        if (relativePath == ".") return trimmed;
        return Path.Combine(trimmed, relativePath);
    }

    private static bool IsStrictlyInside(string parent, string candidate, StringComparison comparison)
    {
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.Length > prefix.Length && candidate.StartsWith(prefix, comparison);
    }

    private static void AddPathCandidate(List<string> target, string candidate, StringComparison comparison)
    {
        AddWithMacTempAlias(target, candidate, comparison);
        if (OperatingSystem.IsWindows() &&
            !IsRelativePath(candidate) &&
            TryExpandWindowsShortPathOrAncestor(candidate) is { Length: > 0 } longPath)
        {
            AddDistinct(target, longPath, comparison);
        }
    }

    private static string? TryExpandWindowsShortPathOrAncestor(string rootedPath)
    {
        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootedPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (WorkspaceFileIdentityReader.TryGetLongPath(normalized) is { } direct)
            return direct;

        var missing = new Stack<string>();
        var cursor = normalized;
        while (true)
        {
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                return null;
            var name = Path.GetFileName(cursor);
            if (!string.IsNullOrEmpty(name)) missing.Push(name);
            cursor = parent;
            if (WorkspaceFileIdentityReader.TryGetLongPath(cursor) is not { } expandedAncestor)
                continue;

            var combined = expandedAncestor;
            while (missing.Count > 0) combined = Path.Combine(combined, missing.Pop());
            return combined;
        }
    }

    private static void AddWithMacTempAlias(List<string> target, string candidate, StringComparison comparison)
    {
        AddDistinct(target, candidate, comparison);
        if (MacTempAlias(candidate) is { } alias)
            AddDistinct(target, alias, comparison);
    }

    private static void AddDistinct(List<string> target, string value, StringComparison comparison)
    {
        foreach (var existing in target)
            if (string.Equals(existing, value, comparison))
                return;
        target.Add(value);
    }

    /// <summary>Bidirectional macOS <c>/tmp</c> &lt;-&gt; <c>/private/tmp</c> alias spelling,
    /// matching <see cref="PolicyProcessSandboxPolicy"/> so grants and denials on either
    /// spelling govern both.</summary>
    internal static string? MacTempAlias(string path)
    {
        if (!OperatingSystem.IsMacOS() || path.Length == 0 || path[0] != '/') return null;
        var normalized = NormalizeUnixForAlias(path);
        if (normalized == "/tmp") return "/private/tmp";
        if (normalized.StartsWith("/tmp/", StringComparison.Ordinal)) return "/private" + normalized;
        if (normalized == "/private/tmp") return "/tmp";
        if (normalized.StartsWith("/private/tmp/", StringComparison.Ordinal)) return normalized["/private".Length..];
        return null;
    }

    private static string NormalizeUnixForAlias(string path)
    {
        if (!path.Contains('.') && !path.EndsWith('/') && !path.Contains("//", StringComparison.Ordinal))
            return path;
        var segments = path.Split('/');
        var stack = new List<string>(segments.Length) { string.Empty };
        for (var index = 1; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..")
            {
                if (stack.Count > 1) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
        }

        return stack.Count == 1 ? "/" : string.Join('/', stack);
    }

    private static string? ResolveRealPathOrExistingAncestor(string rootedPath)
    {
        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootedPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (TryResolveCanonicalPath(normalized) is { } direct)
            return direct;

        var missing = new Stack<string>();
        var cursor = normalized;
        while (true)
        {
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.Ordinal))
                return null;
            var name = Path.GetFileName(cursor);
            if (!string.IsNullOrEmpty(name)) missing.Push(name);
            cursor = parent;
            if (TryResolveCanonicalPath(cursor) is not { } resolvedAncestor)
                continue;

            var combined = resolvedAncestor;
            while (missing.Count > 0) combined = Path.Combine(combined, missing.Pop());
            return combined;
        }
    }

    private static string NormalizeWindowsExtendedPrefix(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[@"\\?\UNC\".Length..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[@"\\?\".Length..];
        return path;
    }

    private static string? TryResolveCanonicalPath(string path) =>
        OperatingSystem.IsWindows()
            ? WorkspacePermissionSurface.TryResolveWindowsCanonicalPath(path)
            : PolicyProcessSandboxPolicy.ResolveRealPath(path);

    private static PermissionKind? ParseKind(string permission)
    {
        return permission switch
        {
            "read" => PermissionKind.Read,
            "write" => PermissionKind.Write,
            "net" => PermissionKind.Net,
            "env" => PermissionKind.Env,
            "run" => PermissionKind.Run,
            "ffi" => PermissionKind.Ffi,
            "sys" => PermissionKind.Sys,
            "import" => PermissionKind.Import,
            _ => null
        };
    }

    private static bool MatchesAny(PermissionKind kind, IReadOnlyList<string> patterns, string value)
    {
        // Canonical semantics live in the permission kind table so the broker and the launch
        // enforcement seams cannot drift: path kinds and run match on a directory boundary,
        // net/import keep prefix matching, and env/sys match whole names.
        return PermissionMatching.MatchesAny(kind, patterns, value);
    }

    private static string DenyReason(PermissionKind kind, string value)
    {
        return $"Requires {PermissionKinds.GetName(kind)} access to {value}";
    }
}
