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

    internal static IReadOnlyCollection<string>? EnumerateWorkspacePathsIfRulesPresent(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot)) return null;
        var hasRules = Directory.Exists(Path.Combine(workspaceRoot, ".agents", "rules")) ||
                       Directory.Exists(Path.Combine(workspaceRoot, ".claude", "rules")) ||
                       Directory.Exists(Path.Combine(workspaceRoot, ".cursor", "rules"));
        if (!hasRules) return null;
        var results = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(workspaceRoot);
        var visited = 0;
        while (pending.Count > 0 && results.Count < 4096 && visited < 512)
        {
            var directory = pending.Dequeue();
            visited++;
            IEnumerable<string> files;
            IEnumerable<string> directories;
            try
            {
                files = Directory.EnumerateFiles(directory);
                directories = Directory.EnumerateDirectories(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                results.Add(Path.GetRelativePath(workspaceRoot, file).Replace('\\', '/'));
                if (results.Count >= 4096) break;
            }

            foreach (var child in directories)
            {
                var name = Path.GetFileName(child);
                if (name is ".git" or "node_modules" or "bin" or "obj" or ".maieutics")
                    continue;
                pending.Enqueue(child);
            }
        }

        return results;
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
