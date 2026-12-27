using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Maieutics.Prompts;

/// <summary>Workspace-relative glob matching shared by glob-scoped rule evaluation.</summary>
internal static class PathGlobMatcher
{
    private const int MaximumCachedMatchers = 256;
    private static readonly ConcurrentDictionary<string, Regex> Matchers = new(StringComparer.Ordinal);

    internal static bool Matches(string pattern, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(relativePath)) return false;
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var compiled = Matchers.GetOrAdd(pattern.Replace('\\', '/'), static value => Compile(value));
        return compiled.IsMatch(normalized);
    }

    private static Regex Compile(string pattern)
    {
        if (Matchers.Count >= MaximumCachedMatchers) Matchers.Clear();
        var builder = new StringBuilder("^");
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            if (character == '*')
            {
                if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                {
                    index++;
                    if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                    {
                        builder.Append("(?:.*/)?");
                        index++;
                    }
                    else
                    {
                        builder.Append(".*");
                    }
                }
                else
                {
                    builder.Append("[^/]*");
                }

                continue;
            }

            builder.Append(character == '?' ? "[^/]" : Regex.Escape(character.ToString()));
        }

        builder.Append('$');
        return new Regex(
            builder.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(100));
    }
}
