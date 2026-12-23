using System.Collections.Immutable;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Plugins;
using Maieutics.Prompts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class PromptOrchestrationObservabilityTests
{
    [Fact(Timeout = 30_000)]
    public async Task PromptsCommandListsContributorsAndTheLatestReport()
    {
        await using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(), null, null,
            NullLogger<MaieuticsAgentSessionManager>.Instance);
        var report = CreateReport();
        manager.PromptReports.Set(manager.Id, report);
        var executor = MaieuticsCommandExecutor.CreateForTesting(sessionManager: manager);

        Assert.True(MaieuticsCommandLanguage.IsCommandCell("%prompts"));
        var normalized = MaieuticsCommandLanguage.NormalizeCommandArguments(["%prompts"]) ??
                         throw new InvalidOperationException("The prompts command did not normalize.");
        Assert.Equal(["%maieutics", "prompts"], normalized);
        var answer = await executor.ExecuteAsync(
            "%prompts", manager.Id, TestContext.Current.CancellationToken);

        Assert.Contains("### Prompts", answer.Markdown);
        Assert.Contains("builtin:session-title-prompt", answer.Markdown);
        Assert.Contains("run kind `root`", answer.Markdown);
        Assert.Contains("`25`/`100` chars", answer.Markdown);
        Assert.Contains("`filtered`", answer.Markdown);
        Assert.Contains("not applicable to this run", answer.Markdown);
        Assert.Contains("`budget exceeded`", answer.Markdown);
        Assert.Contains("truncated", answer.Markdown);
    }

    [Fact]
    public void StatusSummarizesThePromptOrchestration()
    {
        var report = CreateReport();
        var snapshot = new MaieuticsStatusSnapshot(
            new MaieuticsRuntimeStatus(
                1,
                new MaieuticsModelProfileSelection("profile", "profile", false, []),
                new MaieuticsConfigurationReloadInfo(0, MaieuticsConfigurationReloadOutcome.NotAttempted, 1),
                []),
            new WorkspaceSnapshot("/secret/workspace", 1, null),
            new PluginHostStatus(PluginHostState.Ready, 0, 0, false, false),
            [],
            new DenoReplListResult([]),
            Prompts: new PromptStatus(3, 2, report));

        var markdown = MaieuticsStatusRenderer.Render(snapshot);

        Assert.Contains("Prompts: `2`/`3` contributor(s) enabled (`%prompts`)", markdown);
        Assert.Contains("latest run: `25`/`100` chars", markdown);
        Assert.Contains("`2` included", markdown);
        Assert.Contains("`2` skipped", markdown);
    }

    private static PromptCompositionReport CreateReport()
    {
        return new PromptCompositionReport(
            DateTimeOffset.UnixEpoch,
            "root",
            10,
            25,
            100,
            ImmutableArray.Create(
                new PromptCompositionEntryReport(
                    "base", "config", "system-prompt", PromptSourceKind.Base, PromptPhase.Base, 0,
                    PromptEntryStatus.Included, null, 10, false),
                new PromptCompositionEntryReport(
                    "builtin:skills", "builtin:skills", "skills", PromptSourceKind.BuiltInCSharp,
                    PromptPhase.Catalog, 0, PromptEntryStatus.Included, "truncated by the contributor character budget",
                    15, true),
                new PromptCompositionEntryReport(
                    "plugin", "builtin:agents-md", "workspace", PromptSourceKind.BuiltInPlugin,
                    PromptPhase.Workspace, 0, PromptEntryStatus.Filtered, "not applicable to this run", 0, false),
                new PromptCompositionEntryReport(
                    "plugin", "external", "late", PromptSourceKind.Plugin, PromptPhase.Session, 0,
                    PromptEntryStatus.BudgetExceeded, "contributor character budget exhausted", 0, false)));
    }
}
