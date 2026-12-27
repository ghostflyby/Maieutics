using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Maieutics.Plugins;

namespace Maieutics.Execution;

/// <summary>Classifies workspace-relative instruction surfaces: the kernel's core
/// AGENTS.md and <c>.agents/</c> rules plus the active approved plugins' declarative
/// patterns. Core rules are evaluated first and can never be removed by a plugin.</summary>
internal sealed class InstructionSurfaceRegistry
{
    private readonly Func<string?, IReadOnlyList<string>>? _declaredPatterns;
    private readonly ConcurrentDictionary<string, Regex> _matchers = new(StringComparer.Ordinal);
    private const int MaximumCachedMatchers = 256;

    public InstructionSurfaceRegistry(PluginHostManager pluginHosts)
        : this(workspaceRoot => pluginHosts.ForWorkspace(workspaceRoot).GetInstructionSurfacePatterns())
    {
    }

    internal InstructionSurfaceRegistry(Func<string?, IReadOnlyList<string>>? declaredPatterns)
    {
        _declaredPatterns = declaredPatterns;
    }

    internal InstructionSurfaceRegistry(Func<IReadOnlyList<string>>? declaredPatterns = null)
    {
        _declaredPatterns = declaredPatterns is null ? null : _ => declaredPatterns();
    }

    internal static InstructionSurfaceRegistry Core { get; } = new((Func<string?, IReadOnlyList<string>>?)null);

    internal bool IsInstructionSurface(string relativePath, string? workspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var normalized = Normalize(relativePath);
        if (IsCoreInstructionSurface(normalized)) return true;
        if (_declaredPatterns is null) return false;
        foreach (var pattern in _declaredPatterns(workspaceRoot))
        {
            if (pattern.Length == 0) continue;
            if (_matchers.Count >= MaximumCachedMatchers) _matchers.Clear();
            if (_matchers.GetOrAdd(pattern, Compile).IsMatch(normalized)) return true;
        }

        return false;
    }

    internal static string Normalize(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
    }

    internal static bool IsCoreInstructionSurface(string normalized)
    {
        if (normalized.EndsWith("/AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/CLAUDE.md", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "CLAUDE.md", StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized.StartsWith(".agents/", StringComparison.Ordinal) ||
               normalized.Contains("/.agents/", StringComparison.Ordinal) ||
               normalized.StartsWith(".claude/rules/", StringComparison.Ordinal) ||
               normalized.Contains("/.claude/rules/", StringComparison.Ordinal) ||
               normalized.StartsWith(".claude/commands/", StringComparison.Ordinal) ||
               normalized.Contains("/.claude/commands/", StringComparison.Ordinal) ||
               normalized.StartsWith(".claude/agents/", StringComparison.Ordinal) ||
               normalized.Contains("/.claude/agents/", StringComparison.Ordinal) ||
               normalized.StartsWith(".claude/skills/", StringComparison.Ordinal) ||
               normalized.Contains("/.claude/skills/", StringComparison.Ordinal) ||
               normalized.StartsWith(".cursor/rules/", StringComparison.Ordinal) ||
               normalized.Contains("/.cursor/rules/", StringComparison.Ordinal);
    }

    private static Regex Compile(string pattern)
    {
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
            TimeSpan.FromMilliseconds(250));
    }
}
