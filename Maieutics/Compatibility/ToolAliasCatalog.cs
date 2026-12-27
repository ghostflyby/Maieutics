using System.Text.RegularExpressions;

namespace Maieutics.Compatibility;

/// <summary>The canonical Maieutics tool identities one foreign tool alias maps to.</summary>
internal sealed record ToolAliasResolution(
    IReadOnlyList<string> LocalTools,
    IReadOnlyList<string> HostedTools)
{
    internal IEnumerable<string> AllNames => LocalTools.Concat(HostedTools).Distinct(StringComparer.Ordinal);
}

/// <summary>Kernel-owned mapping from foreign coding-agent tool names onto the local
/// functions and provider-hosted capabilities Maieutics exposes, plus the fail-closed
/// validator shared by foreign subagent profiles and hook matchers.</summary>
internal static class ToolAliasCatalog
{
    private static readonly IReadOnlyDictionary<string, ToolAliasResolution> Aliases =
        new Dictionary<string, ToolAliasResolution>(StringComparer.Ordinal)
        {
            ["Read"] = Local("read_text", "read_image"),
            ["Glob"] = Local("list_directory"),
            ["Grep"] = Local("search_text"),
            ["Write"] = Local("write_text"),
            ["Edit"] = Local("edit_text", "apply_patch"),
            ["MultiEdit"] = Local("edit_text", "apply_patch"),
            ["Bash"] = Local("terminal_run"),
            ["WebFetch"] = Hosted(["web_fetch"], "web_fetch"),
            ["WebSearch"] = Hosted([], "web_search"),
            ["CodeExecution"] = Hosted([], "code_interpreter"),
            ["Agent"] = Local("agent_spawn"),
            ["Task"] = Local("agent_spawn")
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> MatcherNamesByTool =
        BuildMatcherNames();

    internal static IReadOnlyList<string> LocalIdentityNames { get; } =
    [
        "list_directory", "read_text", "read_image", "search_text", "write_text", "edit_text",
        "apply_patch", "terminal_run", "terminal_input", "terminal_snapshot", "terminal_paste",
        "terminal_close", "terminal_list", "terminal_interrupt", "web_fetch", "web_search",
        "agent_spawn", "task_wait", "task_cancel", "request_input", "list_requests",
        "answer_request", "set_task_title", "memory_write", "memory_read", "memory_delete",
        "memory_list", "plan_update", "plan_read"
    ];

    internal static IReadOnlyList<string> HostedIdentityNames { get; } =
    [
        "web_fetch", "web_search", "code_interpreter", "file_search"
    ];

    private static readonly HashSet<string> CanonicalToolNames =
        new(LocalIdentityNames.Concat(HostedIdentityNames), StringComparer.Ordinal);

    private static ToolAliasResolution Local(params string[] local) => new(local, []);

    private static ToolAliasResolution Hosted(IReadOnlyList<string> local, params string[] hosted) =>
        new(local, hosted);

    internal static bool TryResolve(string name, out ToolAliasResolution resolution)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Aliases.TryGetValue(name, out resolution!)) return true;
        if (CanonicalToolNames.Contains(name))
        {
            resolution = new ToolAliasResolution(
                LocalIdentityNames.Contains(name, StringComparer.Ordinal) ? [name] : [],
                HostedIdentityNames.Contains(name, StringComparer.Ordinal) ? [name] : []);
            return true;
        }

        resolution = new ToolAliasResolution([], []);
        return false;
    }

    internal static bool IsKnownIdentity(string name) => TryResolve(name, out _);

    /// <summary>Maps an allowlist entry. Unknown entries produce a diagnostic and grant
    /// no tool; valid entries contribute both their local and hosted identities.</summary>
    internal static IReadOnlyList<string> NarrowAllowList(
        IEnumerable<string> names,
        string owner,
        ICollection<string> diagnostics)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!TryResolve(name, out var resolution))
            {
                diagnostics.Add(
                    $"Foreign {owner} allowlist entry '{name}' has no Maieutics tool identity and grants nothing.");
                continue;
            }

            foreach (var identity in resolution.AllNames)
                if (seen.Add(identity))
                    result.Add(identity);
        }

        return result;
    }

    /// <summary>Maps a denylist entry list. Any unknown entry fails the whole list closed:
    /// the caller must invalidate the profile or hook instead of running with a weaker
    /// restriction.</summary>
    internal static bool TryNarrowDenyList(
        IEnumerable<string> names,
        string owner,
        ICollection<string> diagnostics,
        out IReadOnlyList<string> result)
    {
        var mapped = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!TryResolve(name, out var resolution))
            {
                diagnostics.Add(
                    $"Foreign {owner} denylist entry '{name}' has no Maieutics tool identity; the declaration is rejected.");
                result = [];
                return false;
            }

            foreach (var identity in resolution.AllNames)
                if (seen.Add(identity))
                    mapped.Add(identity);
        }

        result = mapped;
        return true;
    }

    /// <summary>Validates a foreign hook matcher as a bounded regular expression and, when
    /// the pattern is a plain tool name with no regex syntax, requires it to resolve to a
    /// known tool identity so an unmappable restriction never silently matches nothing.</summary>
    internal static bool TryCompileMatcher(
        string? matcher,
        string owner,
        ICollection<string> diagnostics,
        out Regex? compiled)
    {
        compiled = null;
        if (string.IsNullOrWhiteSpace(matcher))
        {
            diagnostics.Add($"Foreign {owner} has a blank matcher; the declaration is rejected.");
            return false;
        }

        if (matcher.Length > 256)
        {
            diagnostics.Add($"Foreign {owner} matcher exceeds 256 characters; the declaration is rejected.");
            return false;
        }

        try
        {
            compiled = new Regex(
                matcher,
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(100));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            diagnostics.Add($"Foreign {owner} matcher '{matcher}' is not a valid regular expression; the declaration is rejected.");
            return false;
        }

        if (!LooksLikeRegularExpression(matcher) && !IsKnownIdentity(matcher) &&
            !matcher.StartsWith("mcp__", StringComparison.Ordinal))
        {
            diagnostics.Add(
                $"Foreign {owner} matcher '{matcher}' names an unknown tool and cannot be mapped; the declaration is rejected.");
            compiled = null;
            return false;
        }

        return true;
    }

    internal static bool MatchesTool(Regex matcher, string toolName)
    {
        if (MatchesSafe(matcher, toolName)) return true;
        if (!MatcherNamesByTool.TryGetValue(toolName, out var names)) return false;
        foreach (var name in names)
            if (MatchesSafe(matcher, name))
                return true;
        return false;
    }

    private static bool MatchesSafe(Regex matcher, string value)
    {
        try
        {
            return matcher.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool LooksLikeRegularExpression(string value)
    {
        foreach (var character in value)
            if (character is '^' or '$' or '.' or '*' or '+' or '?' or '(' or ')' or '[' or ']'
                or '{' or '}' or '|' or '\\')
                return true;
        return false;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildMatcherNames()
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (alias, resolution) in Aliases)
        {
            foreach (var identity in resolution.AllNames)
            {
                if (!result.TryGetValue(identity, out var names))
                {
                    names = new List<string> { alias };
                    result[identity] = names;
                }
                else if (!names.Contains(alias, StringComparer.Ordinal))
                {
                    ((List<string>)names).Add(alias);
                }
            }
        }

        return result;
    }
}
