using System.Collections.Frozen;
using Maieutics.Agent;

namespace Maieutics.Prompts;

/// <summary>Declarative applicability: every declared category must match, and within one
/// category at least one listed value must match the run.</summary>
internal sealed record PromptApplicability(
    IReadOnlyCollection<string>? Tools = null,
    IReadOnlyCollection<string>? Mcp = null,
    IReadOnlyCollection<string>? Extensions = null,
    IReadOnlyCollection<AgentRunKind>? RunKinds = null,
    IReadOnlyCollection<AgentOutputTargetKind>? OutputTargets = null,
    IReadOnlyCollection<string>? Capabilities = null)
{
    internal bool Matches(PromptComposeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return (Tools is null || Tools.Any(context.ToolNames.Contains)) &&
               (Mcp is null || Mcp.Any(context.McpServers.Contains)) &&
               (Extensions is null || Extensions.Any(context.ActiveExtensionPoints.Contains)) &&
               (RunKinds is null || RunKinds.Contains(context.RunKind)) &&
               (OutputTargets is null ||
                (context.OutputTarget is { } target && OutputTargets.Contains(target.Kind))) &&
               (Capabilities is null || Capabilities.Any(context.CapabilityNames.Contains));
    }
}

internal static class PromptCapabilityNames
{
    internal static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "streamingText", "functionCalling", "imageInput", "documentInput"
    };

    internal static FrozenSet<string> From(AgentModelCapabilities capabilities)
    {
        var names = new List<string>(4);
        if (capabilities.HasFlag(AgentModelCapabilities.StreamingText)) names.Add("streamingText");
        if (capabilities.HasFlag(AgentModelCapabilities.FunctionCalling)) names.Add("functionCalling");
        if (capabilities.HasFlag(AgentModelCapabilities.ImageInput)) names.Add("imageInput");
        if (capabilities.HasFlag(AgentModelCapabilities.DocumentInput)) names.Add("documentInput");
        return names.ToFrozenSet(StringComparer.Ordinal);
    }
}

internal static class PromptRunKindNames
{
    internal static string ToWireName(AgentRunKind kind)
    {
        return kind switch
        {
            AgentRunKind.Root => "root",
            AgentRunKind.Child => "child",
            AgentRunKind.Detached => "detached",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run kind.")
        };
    }
}

internal static class PromptOutputTargetNames
{
    internal static string ToWireName(AgentOutputTargetKind kind)
    {
        return kind switch
        {
            AgentOutputTargetKind.Human => "human",
            AgentOutputTargetKind.ParentAgent => "parentAgent",
            AgentOutputTargetKind.Unattended => "unattended",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown output target kind.")
        };
    }
}
