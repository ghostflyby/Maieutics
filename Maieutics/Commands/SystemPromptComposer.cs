using System.Collections.Immutable;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Memory;
using Maieutics.Plugins.Contributions;
using Maieutics.Skills;
using Microsoft.Extensions.AI;

namespace Maieutics.Commands;

/// <summary>Composes product instructions against the tools admitted to this run.</summary>
internal sealed class SystemPromptComposer(
    ISystemPromptSource? source,
    SkillCatalog? skills,
    AIFunction? readText,
    WorkspaceInstructions? instructions = null,
    MemoryStore? memory = null)
{
    internal async Task<ImmutableArray<string>> ComposeAsync(
        IReadOnlyList<AIFunction> tools, CancellationToken cancellationToken,
        AgentModelCapabilities capabilities = AgentModelCapabilities.None, AgentOutputTargetKind? target = null)
    {
        var sections = ImmutableArray.CreateBuilder<string>();
        var toolNames = tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        if (source is not null)
        {
            var entries = await source.GetSystemPromptsAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var mcpServers = tools.OfType<IMcpServerTool>().Select(static tool => tool.ServerId)
                .ToHashSet(StringComparer.Ordinal);
            var extensions = source.ActiveExtensionPoints().ToHashSet(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry.AppliesTo?.Matches(toolNames, mcpServers, extensions) == false) continue;
                // The source and name identify approved text without merging independent messages.
                sections.Add($"SystemPrompt {JsonEncodedText.Encode(entry.Source)}/{entry.Name}\n\n{entry.Content}");
            }
        }

        if (skills is not null && readText is not null && tools.Any(tool => ReferenceEquals(tool, readText)) &&
            SkillPromptComposer.Compose(null, skills.Current, toolNames, capabilities, target) is { } skillSection)
            sections.Add(skillSection);

        if (instructions is not null)
            sections.AddRange(await instructions.ComposeAsync(cancellationToken).ConfigureAwait(false));

        if (memory?.ComposePromptSection() is { Length: > 0 } memorySection)
            sections.Add(memorySection);

        return sections.ToImmutable();
    }
}
