using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Mcp;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

public sealed class PromptOrchestratorTests
{
    [Fact(Timeout = 30_000)]
    public async Task CanonicalPhasesAndPriorityOrderingAreDeterministic()
    {
        var orchestrator = new PromptOrchestrator(
        [
            new TestContributor("session", PromptPhase.Session, 0, content: "session"),
            new TestContributor("task", PromptPhase.Task, 0, content: "task"),
            new TestContributor("catalog", PromptPhase.Catalog, 0, content: "catalog"),
            new TestContributor("capabilities-high", PromptPhase.Capabilities, 10, content: "high"),
            new TestContributor("capabilities-low", PromptPhase.Capabilities, -10, content: "low"),
            new TestContributor("workspace", PromptPhase.Workspace, 0, content: "workspace"),
            new TestContributor("memory", PromptPhase.Memory, 0, content: "memory")
        ]);
        var context = Context();

        var first = await orchestrator.ComposeAsync(context, "base", 10_000,
            TestContext.Current.CancellationToken);
        var second = await orchestrator.ComposeAsync(context, "base", 10_000,
            TestContext.Current.CancellationToken);

        Assert.Equal(["low", "high", "catalog", "workspace", "memory", "session", "task"], first.Sections);
        Assert.Equal(first.Sections, second.Sections);
        Assert.Equal(first.Report.Entries.Select(static entry => entry.Name),
            second.Report.Entries.Select(static entry => entry.Name));
        Assert.Equal(PromptSourceKind.Base, first.Report.Entries[0].SourceKind);
    }

    [Fact(Timeout = 30_000)]
    public async Task SourceKindAndSourceOrderBreakPriorityTies()
    {
        var orchestrator = new PromptOrchestrator(
        [
            new TestContributor("external", PromptPhase.Catalog, 0, content: "external",
                PromptSourceKind.Plugin, "a-plugin"),
            new TestContributor("built-in-plugin", PromptPhase.Catalog, 0, content: "built-in-plugin",
                PromptSourceKind.BuiltInPlugin, "b-plugin"),
            new TestContributor("built-in-csharp-b", PromptPhase.Catalog, 0, content: "built-in-csharp-b",
                PromptSourceKind.BuiltInCSharp, "b-source"),
            new TestContributor("built-in-csharp-a", PromptPhase.Catalog, 0, content: "built-in-csharp-a",
                PromptSourceKind.BuiltInCSharp, "a-source")
        ]);

        var result = await orchestrator.ComposeAsync(Context(), null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            ["built-in-csharp-a", "built-in-csharp-b", "built-in-plugin", "SystemPrompt a-plugin/external\n\nexternal"],
            result.Sections);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConfigurationDisablesMovesAndBoundsContributors()
    {
        var configuration = new TestConfigurationSource
        {
            ["disabled"] = new PromptContributorConfig { Enabled = false },
            ["moved"] = new PromptContributorConfig { Phase = PromptPhase.Capabilities, Priority = -5 },
            ["bounded"] = new PromptContributorConfig { MaxCharacters = 5 }
        };
        var orchestrator = new PromptOrchestrator(
        [
            new TestContributor("disabled", PromptPhase.Session, 0, content: "never"),
            new TestContributor("moved", PromptPhase.Task, 0, content: "moved"),
            new TestContributor("bounded", PromptPhase.Workspace, 0, content: "0123456789")
        ], configuration);

        var result = await orchestrator.ComposeAsync(Context(), null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Equal(["moved", "0123…"], result.Sections);
        var disabled = Assert.Single(result.Report.Entries,
            static entry => entry.Id == "disabled" && entry.Status == PromptEntryStatus.Disabled);
        Assert.Equal(PromptPhase.Session, disabled.Phase);
        var moved = Assert.Single(result.Report.Entries, static entry => entry.Id == "moved");
        Assert.Equal(PromptPhase.Capabilities, moved.Phase);
        Assert.Equal(-5, moved.EffectivePriority);
        var bounded = Assert.Single(result.Report.Entries, static entry => entry.Id == "bounded");
        Assert.True(bounded.Truncated);
        Assert.Equal(5, bounded.Characters);
    }

    [Fact(Timeout = 30_000)]
    public async Task ApplicabilityMatchesEveryDeclaredCategory()
    {
        var readText = AIFunctionFactory.Create((string uri) => uri,
            new AIFunctionFactoryOptions { Name = "read_text" });
        var mcp = new McpTool(readText);
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(),
                AgentRunKind.Root,
                [mcp],
                AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling,
                AgentOutputTarget.Human(images: true),
                null),
            "/workspace",
            new HashSet<string>(["Tool"], StringComparer.Ordinal));
        var orchestrator = new PromptOrchestrator(
        [
            new TestContributor("tools", PromptPhase.Catalog, 0, "tools",
                applicability: new PromptApplicability(Tools: ["read_text"])),
            new TestContributor("mcp", PromptPhase.Catalog, 1, "mcp",
                applicability: new PromptApplicability(Mcp: ["catalog"])),
            new TestContributor("extensions", PromptPhase.Catalog, 2, "extensions",
                applicability: new PromptApplicability(Extensions: ["Tool"])),
            new TestContributor("run-kind", PromptPhase.Catalog, 3, "run-kind",
                applicability: new PromptApplicability(RunKinds: [AgentRunKind.Root])),
            new TestContributor("output", PromptPhase.Catalog, 4, "output",
                applicability: new PromptApplicability(OutputTargets: [AgentOutputTargetKind.Human])),
            new TestContributor("capability", PromptPhase.Catalog, 5, "capability",
                applicability: new PromptApplicability(Capabilities: ["functionCalling"])),
            new TestContributor("filtered-run", PromptPhase.Catalog, 6, "filtered-run",
                applicability: new PromptApplicability(RunKinds: [AgentRunKind.Child])),
            new TestContributor("filtered-output", PromptPhase.Catalog, 7, "filtered-output",
                applicability: new PromptApplicability(OutputTargets: [AgentOutputTargetKind.Unattended]))
        ]);

        var result = await orchestrator.ComposeAsync(context, null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Equal(["tools", "mcp", "extensions", "run-kind", "output", "capability"], result.Sections);
        Assert.All(result.Report.Entries.Where(static entry => entry.Name.StartsWith("filtered", StringComparison.Ordinal)),
            static entry => Assert.Equal(PromptEntryStatus.Filtered, entry.Status));
    }

    [Fact(Timeout = 30_000)]
    public async Task FailingContributorIsReportedWithoutFailingTheRun()
    {
        var orchestrator = new PromptOrchestrator(
        [
            new ThrowingContributor(),
            new TestContributor("ok", PromptPhase.Catalog, 0, content: "ok")
        ]);

        var result = await orchestrator.ComposeAsync(Context(), null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Equal(["ok"], result.Sections);
        var failure = Assert.Single(result.Report.Entries,
            static entry => entry.Status == PromptEntryStatus.Failed);
        Assert.Equal("throwing", failure.Id);
        Assert.DoesNotContain("boom", failure.Reason, StringComparison.Ordinal);
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionTitleAndTaskContributorsFollowRunKind()
    {
        var orchestrator = new PromptOrchestrator(
            [new SessionTitlePromptContributor(), new SubagentTaskPromptContributor()]);
        var hostState = new Dictionary<string, object?>
        {
            [PromptHostStateKeys.SessionTitle] = new PromptSessionTitleState("Initial title", false, "auto")
        };
        var capabilities = AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;
        var root = PromptComposeContext.Create(
            new AgentPromptComposeRequest(AgentSessionId.Create(), AgentRunKind.Root, [], capabilities,
                AgentOutputTarget.Human(images: false), "root task"),
            "/workspace", hostState: hostState);
        var child = PromptComposeContext.Create(
            new AgentPromptComposeRequest(AgentSessionId.Create(), AgentRunKind.Child, [], capabilities,
                AgentOutputTarget.ParentModel(capabilities), "child task"),
            "/workspace", hostState: hostState);

        var rootResult = await orchestrator.ComposeAsync(root, null, 10_000,
            TestContext.Current.CancellationToken);
        var childResult = await orchestrator.ComposeAsync(child, null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Contains(rootResult.Sections, static section => section.Contains("Initial title", StringComparison.Ordinal));
        Assert.DoesNotContain(rootResult.Sections, static section => section.Contains("root task", StringComparison.Ordinal));
        Assert.Contains(childResult.Sections, static section => section.Contains("child task", StringComparison.Ordinal));
        Assert.DoesNotContain(childResult.Sections,
            static section => section.Contains("Initial title", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task PluginEntriesUsePerPluginConfigurationAndOptions()
    {
        var source = new ConfigurablePluginSource();
        var configuration = new TestConfigurationSource
        {
            ["builtin:agents-md"] = new PromptContributorConfig
            {
                Phase = PromptPhase.Catalog,
                Priority = 5,
                MaxCharacters = 8,
                Options = JsonSerializer.SerializeToElement(new { marker = "value" })
            },
            ["builtin:agents-md/style"] = new PromptContributorConfig { Priority = 2 }
        };
        var contributor = new PluginPromptContributor(source, configuration);

        var candidates = await contributor.CollectAsync(Context(), null,
            TestContext.Current.CancellationToken);

        var candidate = Assert.Single(candidates);
        Assert.Equal("0123456…", candidate.Content);
        Assert.Equal(PromptPhase.Catalog, candidate.Phase);
        Assert.Equal(2, candidate.Priority);
        Assert.True(candidate.Truncated);
        Assert.Equal(PromptSourceKind.BuiltInPlugin, candidate.SourceKind);
        Assert.Equal("builtin:agents-md", candidate.Source);
        Assert.Equal("value", source.Options?.GetProperty("marker").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task PluginEntryStatusesAndCatalogUsePerPluginIdentity()
    {
        var source = new ConfigurablePluginSource
        {
            Entries =
            [
                new SystemPromptContribution("builtin:agents-md", "style", "ignored"),
                new SystemPromptContribution("builtin:agents-md", "other", "abcdefg"),
                new SystemPromptContribution("builtin:agents-md", "third", "zz")
            ],
            Providers = [new SystemPromptProviderDescriptor("builtin:agents-md", PromptPhase.Workspace, 0, true)]
        };
        var configuration = new TestConfigurationSource
        {
            ["builtin:agents-md"] = new PromptContributorConfig
            {
                Phase = PromptPhase.Catalog,
                Priority = 5,
                MaxCharacters = 5
            },
            ["builtin:agents-md/style"] = new PromptContributorConfig { Enabled = false }
        };
        var contributor = new PluginPromptContributor(source, configuration);
        var orchestrator = new PromptOrchestrator([contributor]);

        var result = await orchestrator.ComposeAsync(Context(), null, 10_000,
            TestContext.Current.CancellationToken);

        var disabled = Assert.Single(result.Report.Entries,
            static entry => entry.Status == PromptEntryStatus.Disabled);
        Assert.Equal("builtin:agents-md/style", disabled.Id);
        Assert.Equal("disabled by configuration", disabled.Reason);
        var budget = Assert.Single(result.Report.Entries,
            static entry => entry.Status == PromptEntryStatus.BudgetExceeded);
        Assert.Equal("builtin:agents-md/third", budget.Id);
        var included = Assert.Single(result.Report.Entries,
            static entry => entry.Status == PromptEntryStatus.Included);
        Assert.Equal("builtin:agents-md/other", included.Id);
        Assert.True(included.Truncated);

        var catalog = Assert.Single(orchestrator.DescribeContributors());
        Assert.Equal("builtin:agents-md", catalog.Id);
        Assert.Equal(PromptSourceKind.BuiltInPlugin, catalog.SourceKind);
        Assert.Equal(PromptPhase.Catalog, catalog.Phase);
        Assert.Equal(5, catalog.Priority);
        Assert.True(catalog.Enabled);
    }

    [Fact(Timeout = 30_000)]
    public async Task FallbackContributorGateAvoidsAnEmptyReportEntry()
    {
        var orchestrator = new PromptOrchestrator(
            [new OutputTargetFallbackPromptContributor(static () => false)]);

        var result = await orchestrator.ComposeAsync(Context(), null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.Empty(result.Sections);
        Assert.Empty(result.Report.Entries);
    }

    [Fact(Timeout = 30_000)]
    public async Task ChildCompositionsDoNotWriteTheLiveSessionReportStore()
    {
        var reports = new PromptCompositionReportStore();
        var orchestrator = new PromptOrchestrator([], reports: reports);
        var sessionId = AgentSessionId.Create();
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                sessionId, AgentRunKind.Child, [], AgentModelCapabilities.StreamingText, null, "task"),
            "/workspace");

        var result = await orchestrator.ComposeAsync(context, null, 10_000,
            TestContext.Current.CancellationToken);

        Assert.True(result.Report.TotalCharacters >= 0);
        Assert.Null(reports.Get(sessionId));
    }

    [Fact]
    public void PluginDeclarationsParsePhasePriorityAndExtendedApplicability()
    {
        using var document = JsonDocument.Parse(
            """[{"name":"style","content":"text","phase":"workspace","priority":-3,"appliesTo":{"runKinds":["root","child"],"outputTargets":["human"],"capabilities":["functionCalling"]}}]""");
        Assert.True(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var entries, out var error,
            PromptPhase.Capabilities));
        var entry = Assert.Single(entries);
        Assert.Equal(PromptPhase.Workspace, entry.Phase);
        Assert.Equal(-3, entry.Priority);
        Assert.Equal([AgentRunKind.Root, AgentRunKind.Child], entry.AppliesTo?.RunKinds);
        Assert.Equal([AgentOutputTargetKind.Human], entry.AppliesTo?.OutputTargets);
        Assert.Equal(["functionCalling"], entry.AppliesTo?.Capabilities);
        Assert.Null(error);
    }

    private static PromptComposeContext Context()
    {
        return PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(),
                AgentRunKind.Root,
                [],
                AgentModelCapabilities.StreamingText,
                AgentOutputTarget.Human(images: false),
                null),
            "/workspace");
    }

    private sealed class TestContributor(
        string id,
        PromptPhase phase,
        int priority,
        string content,
        PromptSourceKind sourceKind = PromptSourceKind.BuiltInCSharp,
        string? source = null,
        PromptApplicability? applicability = null) : IPromptContributor
    {
        public string Id => id;
        public string Source => source ?? id;
        public PromptSourceKind SourceKind => sourceKind;
        public PromptPhase Phase => phase;
        public int Priority => priority;

        public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
            PromptComposeContext context,
            PromptContributorConfig? config,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<PromptSegmentCandidate>>(
                [new PromptSegmentCandidate(id, content, AppliesTo: applicability)]);
        }
    }

    private sealed class ThrowingContributor : IPromptContributor
    {
        public string Id => "throwing";
        public string Source => "throwing";
        public PromptSourceKind SourceKind => PromptSourceKind.BuiltInCSharp;
        public PromptPhase Phase => PromptPhase.Session;
        public int Priority => 0;

        public Task<IReadOnlyList<PromptSegmentCandidate>> CollectAsync(
            PromptComposeContext context,
            PromptContributorConfig? config,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class TestConfigurationSource : IPromptConfigurationSource
    {
        private readonly Dictionary<string, PromptContributorConfig> _configs =
            new(StringComparer.Ordinal);

        public PromptContributorConfig this[string id]
        {
            set => _configs[id] = value;
        }

        public PromptContributorConfig? Resolve(string contributorId) =>
            _configs.GetValueOrDefault(contributorId);
    }

    private sealed class ConfigurablePluginSource : ISystemPromptSource
    {
        internal JsonElement? Options { get; private set; }

        internal IReadOnlyList<SystemPromptContribution> Entries { get; init; } =
            [new SystemPromptContribution("builtin:agents-md", "style", "0123456789")];

        internal IReadOnlyList<SystemPromptProviderDescriptor> Providers { get; init; } = [];

        public Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SystemPromptContribution>>([]);

        public Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
            PromptComposeContext context,
            Func<string, JsonElement?>? optionsAccessor,
            CancellationToken cancellationToken)
        {
            Options = optionsAccessor?.Invoke("builtin:agents-md");
            return Task.FromResult(Entries);
        }

        public IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders(string? workspaceRoot = null) => Providers;
    }

    private sealed class McpTool(AIFunction inner) : DelegatingAIFunction(inner), IMcpServerTool
    {
        public string ServerId => "catalog";
    }
}
