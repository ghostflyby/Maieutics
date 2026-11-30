using System.Collections.Immutable;
using System.Text.Json;
using Maieutics.Mcp;
using Maieutics.Plugins.Contributions;
using Maieutics.Skills;
using Microsoft.Extensions.AI;

namespace Maieutics.Commands;

/// <summary>Composes product instructions against the tools admitted to this run.</summary>
internal sealed class SystemPromptComposer(ISystemPromptSource? source, SkillCatalog? skills, AIFunction? readText)
{
    internal async Task<ImmutableArray<string>> ComposeAsync(
        IReadOnlyList<AIFunction> tools, CancellationToken cancellationToken)
    {
        var sections = ImmutableArray.CreateBuilder<string>();
        if (source is not null)
        {
            var entries = await source.GetSystemPromptsAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var toolNames = tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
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
            SkillPromptComposer.Compose(null, skills.Current) is { } skillSection)
            sections.Add(skillSection);

        return sections.ToImmutable();
    }
}
