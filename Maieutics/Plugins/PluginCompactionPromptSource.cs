using System.Text.Json;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;

namespace Maieutics.Plugins;

/// <summary>Exposes plugin compaction-prompt contributions from <see cref="PluginHostManager" />.</summary>
internal sealed class PluginCompactionPromptSource(PluginHostManager pluginHosts) : ICompactionPromptSource
{
    public Task<IReadOnlyList<CompactionPromptContribution>> GetCompactionPromptsAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken) =>
        pluginHosts.GetCompactionPromptsAsync(context, optionsAccessor, cancellationToken);
}
