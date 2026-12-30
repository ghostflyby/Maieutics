using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class BuiltInSkillTests
{
    [Fact(Timeout = 30_000)]
    public async Task GuidesReadOnDemandThroughResourcesAndComposerReferences()
    {
        var token = TestContext.Current.CancellationToken;
        await using var catalog = SkillCatalog.Create([], TimeProvider.System, NullLogger<SkillCatalog>.Instance,
            includeBuiltIns: true, assets: TestApplicationPaths.BundledAssets);
        var provider = new SkillResourceProvider(catalog);
        Assert.Equal(["maieutics-commands", "maieutics-plugin-api", "maieutics-plugin-authoring", "maieutics-rendering",
            "maieutics-repl", "maieutics-terminal", "maieutics-workspace"], catalog.Current.Skills.Select(skill => skill.Name));
        foreach (var guide in catalog.Current.Skills)
        {
            Assert.Null(guide.BodyPath);
            Assert.Null(guide.BodyText);
            Assert.NotNull(guide.BuiltIn);
            var read = await provider.ReadAsync("skill://" + guide.Name, new ResourceReadRequest(65536), token);
            using var reader = new StreamReader(read.Content);
            var body = await reader.ReadToEndAsync(token);
            Assert.StartsWith("# ", body.TrimStart());
            Assert.DoesNotContain("appliesTo:", body);
            var parts = await FrontendSkillExpansion.ExpandAsync(provider,
                [new FrontendSkillMarkers.Marker(guide.Name, guide.Name)], token);
            Assert.Contains(body.Trim(), Assert.IsType<TextContent>(Assert.Single(parts)).Text);
        }

        var companion = await provider.ReadAsync("skill://maieutics-plugin-authoring/plugin-api.md",
            new ResourceReadRequest(65536), token);
        using (var reader = new StreamReader(companion.Content))
        {
            Assert.Contains("# Plugin API reference", await reader.ReadToEndAsync(token));
        }

        var error = await Assert.ThrowsAsync<ResourceException>(async () =>
            await provider.ReadAsync("skill://maieutics-repl", new ResourceReadRequest(1), token));
        Assert.Equal("resource_too_large", error.Code);
    }

    [Fact]
    public void RunContextControlsTheIndexWithoutInliningTheGuides()
    {
        var snapshot = new SkillCatalogSnapshot(BuiltInSkillSource.Load(TestApplicationPaths.BundledAssets), []);
        var human = SkillPromptComposer.Compose(null, snapshot, new HashSet<string> { "read_text", "repl_execute", "terminal_run" },
            AgentModelCapabilities.FunctionCalling, AgentOutputTargetKind.Human);
        Assert.NotNull(human);
        Assert.Contains("skill://maieutics-repl", human);
        Assert.Contains("skill://maieutics-terminal", human);
        Assert.Contains("skill://maieutics-plugin-authoring", human);
        Assert.Contains("skill://maieutics-rendering", human);
        Assert.DoesNotContain("Deno.jupyter.display", human);
        var child = SkillPromptComposer.Compose(null, snapshot, new HashSet<string> { "read_text" },
            AgentModelCapabilities.StreamingText, AgentOutputTargetKind.ParentAgent);
        Assert.NotNull(child);
        Assert.Contains("skill://maieutics-workspace", child);
        Assert.DoesNotContain("skill://maieutics-rendering", child);
        Assert.DoesNotContain("skill://maieutics-repl", child);
        Assert.DoesNotContain("skill://maieutics-terminal", child);
        Assert.DoesNotContain("skill://maieutics-plugin-authoring", child);
        var withoutTools = SkillPromptComposer.Compose(null, snapshot, target: AgentOutputTargetKind.Human);
        Assert.NotNull(withoutTools);
        Assert.Contains("skill://maieutics-commands", withoutTools);
        Assert.DoesNotContain("skill://maieutics-repl", withoutTools);
        Assert.Null(SkillPromptComposer.Compose(null, snapshot, new HashSet<string>(),
            AgentModelCapabilities.None, AgentOutputTargetKind.Unattended));
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthoredGuidesTakePrecedence(bool workspace)
    {
        await using var area = TempArea.Create("skill-overrides");
        var source = workspace ? SkillSource.Workspace : SkillSource.User;
        var directory = Directory.CreateDirectory(Path.Combine(area.Path, "maieutics-repl"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "SKILL.md"),
            "---\nname: maieutics-repl\ndescription: Custom guide\n---\nLocal content", TestContext.Current.CancellationToken);
        await using var catalog = SkillCatalog.Create([(source, area.Path)], TimeProvider.System,
            NullLogger<SkillCatalog>.Instance, includeBuiltIns: true, assets: TestApplicationPaths.BundledAssets);
        var winner = Assert.Single(catalog.Current.Skills, guide => guide.Name == "maieutics-repl");
        Assert.Equal(source, winner.Source);
        Assert.Null(winner.BuiltIn);
        Assert.Equal("Custom guide", winner.Description);
    }
}
