using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Identifies the role one run plays in a conversation tree.</summary>
internal enum AgentRunKind
{
    /// <summary>A conversation's outermost run.</summary>
    Root,

    /// <summary>A child run spawned by and awaited inside a parent run.</summary>
    Child,

    /// <summary>A session-scoped child run without an owning parent run.</summary>
    Detached
}

/// <summary>The immutable per-run context handed to a host's system-instruction composer.</summary>
internal sealed record AgentPromptComposeRequest(
    AgentSessionId SessionId,
    AgentRunKind RunKind,
    IReadOnlyList<AIFunction> Tools,
    AgentModelCapabilities Capabilities,
    AgentOutputTarget? OutputTarget,
    string? TaskInstructions)
{
    /// <summary>Workspace-relative path hints referenced by the submitted turn text.</summary>
    internal IReadOnlyList<string> ReferencedPaths { get; init; } = [];

    internal static IReadOnlyList<string> ExtractReferencedPaths(AgentTurn? turn)
    {
        if (turn is null) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in turn.Contents.OfType<TextContent>())
        {
            if (string.IsNullOrEmpty(content.Text)) continue;
            foreach (var raw in content.Text.Split(
                         (char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = raw.Trim('"', '\'', '`', ',', ';', ':', ')', ']', '}', '<', '>', '(', '[', '{');
                if (token.Length is 0 or > 256 || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    token.Contains('\n') || token.Contains('\r') || token.Contains('\0'))
                    continue;
                token = token.Replace('\\', '/');
                while (token.StartsWith("./", StringComparison.Ordinal)) token = token[2..];
                token = token.TrimEnd('.', ',', ';', ':', '!', '?');
                if (token.Length == 0 || token.Any(char.IsControl)) continue;
                var looksLikePath = token.Contains('/') ||
                                    (token.Contains('.') && token.IndexOf('.') > 0 &&
                                     token[(token.LastIndexOf('.') + 1)..].All(char.IsAsciiLetterOrDigit));
                if (!looksLikePath || !seen.Add(token)) continue;
                result.Add(token);
                if (result.Count >= 64) return result;
            }
        }

        return result;
    }
}
