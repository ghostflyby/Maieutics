using System.Text;
using Maieutics.Agent;
using Maieutics.Prompts;

namespace Maieutics.Commands;

/// <summary>Renders the registered prompt contributors and the latest per-session
/// composition report for the <c>%prompts</c> command.</summary>
internal static class PromptOrchestrationRenderer
{
    internal static string Render(
        IReadOnlyList<PromptContributorDescriptor> contributors,
        PromptCompositionReport? report,
        AgentSessionId sessionId)
    {
        var output = new StringBuilder("### Prompts\n\n## Contributors\n\n");
        if (contributors.Count == 0)
        {
            output.AppendLine("No prompt contributors are registered.");
        }
        else
        {
            foreach (var contributor in contributors)
            {
                output.Append("- ")
                    .Append(MarkdownText.CodeSpan(contributor.Id))
                    .Append(" — ")
                    .Append(MarkdownText.CodeSpan(contributor.SourceKind.ToString()))
                    .Append(", phase ")
                    .Append(MarkdownText.CodeSpan(PromptPhases.ToWireName(contributor.Phase)))
                    .Append(", priority ")
                    .Append(MarkdownText.CodeSpan(contributor.Priority.ToString()))
                    .Append(contributor.Enabled ? ", enabled" : ", disabled");
                if (contributor.MaxCharacters is { } maximum)
                    output.Append(", max ")
                        .Append(MarkdownText.CodeSpan(maximum.ToString()))
                        .Append(" chars");
                output.AppendLine();
            }
        }

        output.AppendLine().AppendLine("## Latest composition").AppendLine();
        if (report is null)
        {
            output.Append("No prompt composition has run for session ")
                .Append(MarkdownText.CodeSpan(sessionId.ToString()))
                .AppendLine(" yet.");
            return output.ToString();
        }

        output.Append("Session ")
            .Append(MarkdownText.CodeSpan(sessionId.ToString()))
            .Append(": run kind ")
            .Append(MarkdownText.CodeSpan(report.RunKind))
            .Append(", base ")
            .Append(MarkdownText.CodeSpan(report.BaseCharacters.ToString()))
            .Append(" chars, total ")
            .Append(MarkdownText.CodeSpan(report.TotalCharacters.ToString()))
            .Append('/')
            .Append(MarkdownText.CodeSpan(report.MaxInstructionCharacters.ToString()))
            .AppendLine(" chars.");
        foreach (var entry in report.Entries)
        {
            output.Append("- ")
                .Append(MarkdownText.CodeSpan(entry.Source))
                .Append('/')
                .Append(MarkdownText.CodeSpan(entry.Name))
                .Append(" (id ")
                .Append(MarkdownText.CodeSpan(entry.Id))
                .Append(", ")
                .Append(MarkdownText.CodeSpan(entry.SourceKind.ToString()))
                .Append(", phase ")
                .Append(MarkdownText.CodeSpan(PromptPhases.ToWireName(entry.Phase)))
                .Append(", priority ")
                .Append(MarkdownText.CodeSpan(entry.EffectivePriority.ToString()))
                .Append("): ")
                .Append(MarkdownText.CodeSpan(StatusName(entry.Status)))
                .Append(", ")
                .Append(MarkdownText.CodeSpan(entry.Characters.ToString()))
                .Append(" chars");
            if (entry.Truncated) output.Append(", truncated");
            if (entry.Reason is { Length: > 0 } reason)
                output.Append(" — ").Append(MarkdownText.PlainText(reason));
            output.AppendLine();
        }

        return output.ToString();
    }

    private static string StatusName(PromptEntryStatus status)
    {
        return status switch
        {
            PromptEntryStatus.Included => "included",
            PromptEntryStatus.Disabled => "disabled",
            PromptEntryStatus.Filtered => "filtered",
            PromptEntryStatus.Empty => "empty",
            PromptEntryStatus.Failed => "failed",
            PromptEntryStatus.BudgetExceeded => "budget exceeded",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown prompt entry status.")
        };
    }
}
