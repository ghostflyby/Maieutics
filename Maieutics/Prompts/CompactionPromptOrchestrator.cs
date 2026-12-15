using System.Text.Json;
using Maieutics.Configuration;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Prompts;

/// <summary>Orders active compaction directives and applies contributor enablement.</summary>
internal sealed class CompactionPromptOrchestrator(
    ICompactionPromptSource? source,
    IMaieuticsRuntimeConfiguration? configuration)
{
    internal async Task<string> ComposeAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        if (source is null) return string.Empty;
        var entries = await source.GetCompactionPromptsAsync(context, optionsAccessor, cancellationToken)
            .ConfigureAwait(false);
        var ordered = entries
            .Where(entry => configuration?.IsCompactionContributorEnabled(entry.Source) ?? true)
            .OrderBy(static entry => entry.Priority)
            .ThenBy(static entry => entry.Source.StartsWith("builtin:", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(static entry => entry.Source, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Name, StringComparer.Ordinal)
            .Select(static entry => entry.Content)
            .ToArray();
        return string.Join("\n\n", ordered);
    }
}
