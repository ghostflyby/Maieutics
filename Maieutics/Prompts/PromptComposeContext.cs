using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.AI;

namespace Maieutics.Prompts;

/// <summary>Immutable per-run input to prompt composition. Host-only state stays in
/// <see cref="HostState" /> and is never serialized to a Deno worker.</summary>
internal sealed record PromptComposeContext(
    AgentSessionId? SessionId,
    AgentRunKind RunKind,
    string? WorkspaceRoot,
    ImmutableArray<AIFunction> Tools,
    IReadOnlySet<string> ToolNames,
    IReadOnlySet<string> McpServers,
    IReadOnlySet<string> ActiveExtensionPoints,
    AgentModelCapabilities Capabilities,
    IReadOnlySet<string> CapabilityNames,
    AgentOutputTarget? OutputTarget,
    string? TaskInstructions,
    IReadOnlyDictionary<string, object?> HostState,
    IReadOnlyCollection<string>? WorkspaceFilePaths = null)
{
    internal static PromptComposeContext Create(
        AgentPromptComposeRequest request,
        string? workspaceRoot,
        IReadOnlySet<string>? activeExtensionPoints = null,
        IReadOnlyDictionary<string, object?>? hostState = null,
        IReadOnlyCollection<string>? workspaceFilePaths = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tools = request.Tools.ToImmutableArray();
        return new PromptComposeContext(
            request.SessionId,
            request.RunKind,
            workspaceRoot,
            tools,
            tools.Select(static tool => tool.Name).ToFrozenSet(StringComparer.Ordinal),
            tools.OfType<IMcpServerTool>()
                .Select(static tool => tool.ServerId)
                .ToFrozenSet(StringComparer.Ordinal),
            activeExtensionPoints ?? FrozenSet<string>.Empty,
            request.Capabilities,
            PromptCapabilityNames.From(request.Capabilities),
            request.OutputTarget,
            request.TaskInstructions,
            hostState ?? ImmutableDictionary<string, object?>.Empty,
            workspaceFilePaths ?? ExtractReferencedPaths(request.InputTexts));
    }

    private static readonly Regex LineSuffix = new(
        @":\d+(?::\d+)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static IReadOnlyList<string> ExtractReferencedPaths(IReadOnlyList<string> inputTexts)
    {
        if (inputTexts.Count == 0) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in inputTexts)
        {
            if (string.IsNullOrEmpty(input)) continue;
            foreach (var raw in input.Split(
                         (char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = raw.Trim('"', '\'', '`', ',', ';', ':', ')', ']', '}', '<', '>', '(', '[', '{');
                if (token.Length is 0 or > 512 ||
                    token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    token.Contains('\n') || token.Contains('\r') || token.Contains('\0'))
                    continue;
                token = token.TrimEnd('.', ',', ';', '!', '?');
                if (token.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase))
                {
                    token = LineSuffix.Replace(token, string.Empty);
                    if (!WorkspaceSnapshot.TryParseWorkspaceUri(token, out var segments) ||
                        segments.Count == 0)
                        continue;
                    var workspaceRelative = string.Join('/', segments);
                    if (seen.Add(workspaceRelative))
                    {
                        result.Add(workspaceRelative);
                        if (result.Count >= 64) return result;
                    }

                    continue;
                }

                token = token.Split('?', '#')[0];
                token = token.Replace('\\', '/').TrimEnd('.', ',', ';', '!', '?');
                token = LineSuffix.Replace(token, string.Empty).TrimEnd('.', ',', ';', '!', '?');
                while (token.StartsWith("./", StringComparison.Ordinal)) token = token[2..];
                if (token.Length == 0 || token.Any(char.IsControl) || token.Contains(' ')) continue;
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

internal static class PromptHostStateKeys
{
    internal const string SessionTitle = "session-title";
}
