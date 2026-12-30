using System.Text.RegularExpressions;

namespace Maieutics.Execution;

/// <summary>
///     The rg-style glob the search filters accept (ADR 0042 stage F-II): `**`
///     crosses separators, `*` and `?` stay within one segment, and a glob
///     without a separator matches the file name at any depth (the gitignore
///     rule). Matching is case-insensitive — the extension host's matcher uses
///     the same rule, so the two search surfaces agree.
/// </summary>
internal sealed partial class SearchGlobs(IReadOnlyList<string>? include, IReadOnlyList<string>? exclude)
{
    private readonly PreparedGlob[] _include = Prepare(include);
    private readonly PreparedGlob[] _exclude = Prepare(exclude);

    private readonly record struct PreparedGlob(Regex Matcher, bool WholePath, Regex? SubtreeMatcher);

    internal bool Passes(string relativePath, string fileName)
    {
        foreach (var glob in _exclude)
            if (Matches(glob, relativePath, fileName)) return false;

        if (_include.Length == 0) return true;
        foreach (var glob in _include)
            if (Matches(glob, relativePath, fileName)) return true;

        return false;
    }

    /// <summary>Whether an exclude glob matches an entire directory subtree so local
    /// traversal can skip descending into it without counting its children against the
    /// workspace entry limit. Path-scoped patterns without a trailing <c>/**</c> (for example
    /// <c>src/*</c>) only exclude direct matches and must not prune child directories whose
    /// descendants can still pass file filtering.</summary>
    internal bool IsDirectoryExcluded(string relativePath, string directoryName)
    {
        foreach (var glob in _exclude)
        {
            if (!glob.WholePath && Matches(glob, relativePath, directoryName)) return true;
            if (glob.SubtreeMatcher is not null && glob.SubtreeMatcher.IsMatch(relativePath))
                return true;
        }

        return false;
    }

    private static PreparedGlob[] Prepare(IReadOnlyList<string>? patterns) =>
        patterns?.Select(static pattern =>
        {
            var wholePath = pattern.Contains('/');
            Regex? subtree = null;
            if (wholePath && pattern.EndsWith("/**", StringComparison.Ordinal) && pattern.Length > 3)
                subtree = GlobRegex(pattern[..^3]);
            return new PreparedGlob(GlobRegex(pattern), wholePath, subtree);
        }).ToArray() ?? [];

    private static bool Matches(
        PreparedGlob glob,
        string relativePath,
        string fileName)
    {
        if (glob.WholePath) return glob.Matcher.IsMatch(relativePath);

        // A separator-free glob matches both the file name and each ancestor segment.
        var path = relativePath.AsSpan();
        foreach (var segment in path.SplitAny("/\\"))
            if (glob.Matcher.IsMatch(path[segment])) return true;

        return glob.Matcher.IsMatch(fileName);
    }

    [GeneratedRegex(@"[.+^${}()|\[\]\\]")]
    private static partial Regex MetaCharacters();

    private static Regex GlobRegex(string pattern)
    {
        var source = "^" + MetaCharacters()
            .Replace(pattern, "\\$&")
            .Replace("**", "\u0000")
            .Replace("*", "[^/]*")
            .Replace("?", "[^/]")
            .Replace("\u0000", ".*") + "$";
        return new Regex(source, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
