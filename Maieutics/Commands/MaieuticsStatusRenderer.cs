using System.Text;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Prompts;

namespace Maieutics.Commands;

internal static class MaieuticsStatusRenderer
{
    internal static string Render(MaieuticsStatusSnapshot snapshot)
    {
        var output = new StringBuilder("### Maieutics status\n\n");
        output.Append("- Configuration: version ")
            .Append(MarkdownText.CodeSpan(snapshot.Runtime.Version.ToString()));
        var reload = snapshot.Runtime.LastReload;
        if (reload.Outcome == MaieuticsConfigurationReloadOutcome.NotAttempted)
        {
            output.AppendLine("; no reload has completed since startup");
        }
        else
        {
            output.Append("; last reload ")
                .Append(MarkdownText.CodeSpan(ReloadOutcome(reload.Outcome)))
                .Append(" (attempt ")
                .Append(MarkdownText.CodeSpan(reload.Attempt.ToString()))
                .Append(", active version ")
                .Append(MarkdownText.CodeSpan(reload.ActiveVersion.ToString()))
                .AppendLine(")");
        }

        var selection = snapshot.Runtime.ModelSelection;
        if (selection.Profiles.Count == 0)
        {
            output.AppendLine("- Model: not configured");
        }
        else
        {
            var profile = selection.Profiles.Single(static profile => profile.IsSelected);
            var selectionSource = profile.IsAutomatic
                ? "automatic session override"
                : selection.HasSessionOverride
                    ? "session override"
                    : "configured default";
            output.Append("- Model: profile ")
                .Append(MarkdownText.CodeSpan(profile.Id))
                .Append(" (")
                .Append(selectionSource)
                .Append("), source ")
                .Append(MarkdownText.CodeSpan(profile.SourceId))
                .Append(", provider ")
                .Append(MarkdownText.CodeSpan(profile.Provider))
                .Append(", model ")
                .Append(MarkdownText.CodeSpan(profile.Model))
                .AppendLine();
        }

        if (snapshot.Runtime.CapabilityProfiles.Count == 0)
        {
            output.AppendLine("- Capabilities: no model profiles");
        }
        else
        {
            output.AppendLine("- Capabilities:");
            foreach (var capability in snapshot.Runtime.CapabilityProfiles)
            {
                output.Append("  - source ")
                    .Append(MarkdownText.CodeSpan(capability.SourceId))
                    .Append(", model ")
                    .Append(MarkdownText.CodeSpan(capability.ModelId))
                    .Append(": ")
                    .Append(MarkdownText.CodeSpan(CapabilityNames(capability.Capabilities)));
                if (capability.HostedCapabilities.Count > 0)
                    output.Append("; hosted ")
                        .Append(MarkdownText.CodeSpan(string.Join(", ", capability.HostedCapabilities)));

                if (capability.PotentialCapabilities.Count > 0)
                    output.Append("; potential ")
                        .Append(MarkdownText.CodeSpan(string.Join(", ", capability.PotentialCapabilities)));

                output.AppendLine(capability.Matched
                    ? " (endpoint profile matched)"
                    : capability.KnownVendor
                        ? " (known vendor)"
                        : " (declared baseline)");
            }
        }

        if (snapshot.Workspace is { } workspace)
        {
            output.Append("- Workspace: ")
                .Append("bound")
                .Append(" (version ")
                .Append(MarkdownText.CodeSpan(workspace.Version.ToString()))
                .AppendLine("; path redacted)");
        }
        else
        {
            output.AppendLine("- Workspace: unbound");
        }

        if (snapshot.Runtime.Sandbox is { } sandbox)
        {
            output.Append("- Process sandbox: mode ")
                .Append(MarkdownText.CodeSpan(sandbox.Mode))
                .Append("; ")
                .Append(sandbox.LauncherAvailable
                    ? "launcher "
                    : "no native launcher (")
                .Append(MarkdownText.CodeSpan(sandbox.Launcher ?? sandbox.Detail))
                .AppendLine(sandbox.LauncherAvailable ? string.Empty : ")");
        }

        var plugins = snapshot.Plugins;
        output.Append("- Plugins: ")
            .Append(MarkdownText.CodeSpan(plugins.State.ToString()))
            .Append("; discovered ")
            .Append(MarkdownText.CodeSpan(plugins.PluginCount.ToString()))
            .Append(", registrations ")
            .Append(MarkdownText.CodeSpan(plugins.RegistrationCount.ToString()))
            .Append(", control ")
            .AppendLine(plugins.HostProcessRequired
                ? plugins.ControlConnected ? "connected" : "disconnected"
                : "not required");
        output.Append("  - Presenters: tool ")
            .Append(MarkdownText.CodeSpan(snapshot.ToolPresenters.ToString()))
            .Append(", artifact ")
            .Append(MarkdownText.CodeSpan(snapshot.ArtifactPresenters.ToString()))
            .AppendLine();
        foreach (var presenter in snapshot.Presenters)
            output.Append("    - ")
                .Append(MarkdownText.CodeSpan(presenter.Kind))
                .Append(' ')
                .Append(MarkdownText.CodeSpan(presenter.Name))
                .Append(" (")
                .Append(MarkdownText.PlainText(presenter.PluginId))
                .AppendLine(")");
        if (plugins.PendingApprovals > 0)
        {
            output.Append("  - ")
                .Append(MarkdownText.CodeSpan(plugins.PendingApprovals.ToString()))
                .Append(" plugin(s) pending approval (")
                .Append(MarkdownText.CodeSpan("%plugin list"))
                .Append(", ")
                .Append(MarkdownText.CodeSpan("%plugin approve <id>"))
                .AppendLine(")");
        }

        if (snapshot.PluginRecommendations is { Count: > 0 } recommendations)
        {
            var notInstalled = recommendations.Count(static item => !item.Installed);
            var pendingApproval = recommendations.Count(static item => item is { Installed: true, Approved: false });
            output.Append("- Plugin recommendations: ")
                .Append(MarkdownText.CodeSpan(recommendations.Count.ToString()))
                .Append(" (")
                .Append(MarkdownText.CodeSpan(notInstalled.ToString()))
                .Append(" not installed");
            if (pendingApproval > 0)
                output.Append(", ")
                    .Append(MarkdownText.CodeSpan(pendingApproval.ToString()))
                    .Append(" pending approval");
            output.Append("; ")
                .Append(MarkdownText.CodeSpan("%plugin list"))
                .AppendLine(")");
        }

        if (snapshot.Prompts is { } prompts)
        {
            output.Append("- Prompts: ")
                .Append(MarkdownText.CodeSpan(prompts.EnabledContributors.ToString()))
                .Append('/')
                .Append(MarkdownText.CodeSpan(prompts.TotalContributors.ToString()))
                .Append(" contributor(s) enabled (")
                .Append(MarkdownText.CodeSpan("%prompts"))
                .AppendLine(")");
            if (prompts.LatestReport is { } report)
            {
                var included = report.Entries.Count(static entry =>
                    entry.Status == PromptEntryStatus.Included);
                var skipped = report.Entries.Count(static entry =>
                    entry.Status != PromptEntryStatus.Included);
                var truncated = report.Entries.Count(static entry => entry.Truncated);
                output.Append("  - latest run: ")
                    .Append(MarkdownText.CodeSpan(report.TotalCharacters.ToString()))
                    .Append('/')
                    .Append(MarkdownText.CodeSpan(report.MaxInstructionCharacters.ToString()))
                    .Append(" chars, ")
                    .Append(MarkdownText.CodeSpan(included.ToString()))
                    .Append(" included, ")
                    .Append(MarkdownText.CodeSpan(skipped.ToString()))
                    .Append(" skipped, ")
                    .Append(MarkdownText.CodeSpan(truncated.ToString()))
                    .AppendLine(" truncated");
            }
        }

        if (snapshot.SubagentProfiles is { Length: > 0 } profiles)
        {
            output.Append("- Subagent profiles: ")
                .AppendLine(string.Join(", ", profiles.Select(static profile =>
                    $"{MarkdownText.CodeSpan(profile.Name)} ({MarkdownText.CodeSpan(profile.Source)}" +
                    (profile.Enabled ? "" : ", disabled") + ")")));
        }

        if (snapshot.McpServers.Count == 0)
        {
            output.AppendLine("- MCP: no servers enabled");
        }
        else
        {
            output.AppendLine("- MCP:");
            foreach (var server in snapshot.McpServers)
                output.Append("  - ")
                    .Append(MarkdownText.CodeSpan(server.Id))
                    .Append(": ")
                    .Append(MarkdownText.CodeSpan(server.State.ToString()))
                    .Append(" (")
                    .Append(MarkdownText.CodeSpan(server.Tools.Count.ToString()))
                    .AppendLine(" tools)");
        }

        if (snapshot.Skills is { } skills)
        {
            output.Append("- Skills: ")
                .Append(MarkdownText.CodeSpan(skills.TotalSkills.ToString()))
                .Append(" (workspace ")
                .Append(MarkdownText.CodeSpan(skills.WorkspaceSkills.ToString()))
                .Append(", user ")
                .Append(MarkdownText.CodeSpan(skills.UserSkills.ToString()));
            if (skills.Diagnostics > 0)
                output.Append(", diagnostics ")
                    .Append(MarkdownText.CodeSpan(skills.Diagnostics.ToString()));
            output.AppendLine(")");
        }

        if (snapshot.Repls.Sessions.Count == 0)
        {
            output.AppendLine("- Deno REPLs: no sessions");
        }
        else
        {
            output.AppendLine("- Deno REPLs:");
            foreach (var repl in snapshot.Repls.Sessions)
            {
                output.Append("  - ")
                    .Append(MarkdownText.CodeSpan(repl.SessionId))
                    .Append(": generation ")
                    .Append(MarkdownText.CodeSpan(repl.Generation.ToString()))
                    .Append(", state ")
                    .Append(MarkdownText.CodeSpan(repl.State));
                if (repl.IsDefault) output.Append(" (default)");

                output.AppendLine();
            }
        }

        return output.ToString();
    }

    private static string ReloadOutcome(MaieuticsConfigurationReloadOutcome outcome)
    {
        return outcome switch
        {
            MaieuticsConfigurationReloadOutcome.Unchanged => "unchanged",
            MaieuticsConfigurationReloadOutcome.Applied => "applied",
            MaieuticsConfigurationReloadOutcome.Rejected => "rejected",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown reload outcome.")
        };
    }

    private static string CapabilityNames(AgentModelCapabilities capabilities)
    {
        return string.Join(
            ", ",
            Enum.GetValues<AgentModelCapabilities>()
                .Where(value => value != AgentModelCapabilities.None &&
                                (capabilities & value) == value)
                .Select(static value => value.ToString()));
    }
}
