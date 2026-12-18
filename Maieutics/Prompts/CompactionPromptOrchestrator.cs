using System.Diagnostics;
using System.Text.Json;
using Maieutics.Configuration;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Prompts;

/// <summary>Orders active compaction directives and applies contributor enablement.</summary>
internal sealed class CompactionPromptOrchestrator(
    ICompactionPromptSource? source,
    IMaieuticsRuntimeConfiguration? configuration,
    ILogger? logger = null)
{
    internal async Task<string> ComposeAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        if (source is null) return string.Empty;
        var started = Stopwatch.GetTimestamp();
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
        var truncated = entries.Any(static entry => entry.Truncated);
        var composed = string.Join("\n\n", ordered);
        logger?.LogDebug(
            "CompactionPrompt composition status={Status} collected={Collected} selected={Selected} characters={Characters} truncated={Truncated} durationMs={DurationMs}.",
            ordered.Length == 0 ? "empty" : "ok",
            entries.Count, ordered.Length, composed.Length, truncated,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return composed;
    }
}
