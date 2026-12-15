using Maieutics.Execution;
using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

public sealed class InstructionSurfaceRegistryTests
{
    [Fact]
    public void CorePatternsAlwaysApplyAndDeclaredPatternsAreAdditive()
    {
        var patterns = new List<string> { "**/TASKS.md", "docs/**" };
        var registry = new InstructionSurfaceRegistry(() => patterns);

        Assert.True(registry.IsInstructionSurface("AGENTS.md"));
        Assert.True(registry.IsInstructionSurface("src/AGENTS.md"));
        Assert.True(registry.IsInstructionSurface(".agents/skills/x/SKILL.md"));
        Assert.True(registry.IsInstructionSurface("src/.agents/x"));
        Assert.True(registry.IsInstructionSurface("TASKS.md"));
        Assert.True(registry.IsInstructionSurface("src/TASKS.md"));
        Assert.True(registry.IsInstructionSurface("docs/a/b.md"));
        Assert.False(registry.IsInstructionSurface("src/notes.md"));

        patterns.Clear();
        Assert.True(registry.IsInstructionSurface(".agents/skills/x/SKILL.md"));
        Assert.False(registry.IsInstructionSurface("TASKS.md"));
    }

    [Fact(Timeout = 30_000)]
    public async Task DeclaredPatternsParticipateInTheManifestFingerprint()
    {
        await using var root = TempArea.Create("instruction-surface-fingerprint");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/instruction-surface","version":"0.1.0"}""",
            TestContext.Current.CancellationToken);
        var manifest = Path.Combine(root.Path, "maieutics.json");
        await File.WriteAllTextAsync(manifest,
            """{"extensions":{"InstructionSurface":[{"pattern":"**/TASKS.md"}]}}""",
            TestContext.Current.CancellationToken);

        Assert.True(PluginManifest.TryLoad(root.Path, out var first, out var error), error);
        Assert.Equal(["**/TASKS.md"], first.InstructionSurfacePatterns);

        await File.WriteAllTextAsync(manifest,
            """{"extensions":{"InstructionSurface":[{"pattern":"**/TASKS.md"},{"pattern":"docs/**"}]}}""",
            TestContext.Current.CancellationToken);
        Assert.True(PluginManifest.TryLoad(root.Path, out var second, out error), error);
        Assert.Equal(["**/TASKS.md", "docs/**"], second.InstructionSurfacePatterns);
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(first), PluginDeclarationFingerprint.Compute(second));
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(first));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("""[{"pattern":"*"}]""")]
    [InlineData("""[{"pattern":"**"}]""")]
    [InlineData("""[{"pattern":"**/*"}]""")]
    [InlineData("""[{"pattern":"*.md"}]""")]
    [InlineData("""[{"pattern":"../AGENTS.md"}]""")]
    [InlineData("""[{"pattern":"/AGENTS.md"}]""")]
    [InlineData("""[{"pattern":""}]""")]
    [InlineData("""[{"pattern":"**/AGENTS.md","extra":true}]""")]
    public async Task OverlyBroadOrInvalidPatternsFailTheManifest(string entries)
    {
        await using var root = TempArea.Create("instruction-surface-invalid");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/instruction-surface","version":"0.1.0"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            "{\"extensions\":{\"InstructionSurface\":" + entries + "}}",
            TestContext.Current.CancellationToken);

        Assert.False(PluginManifest.TryLoad(root.Path, out _, out var error));
        Assert.Contains("InstructionSurface", error, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60_000)]
    public async Task OnlyApprovedPluginsContributePatterns()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host uses the Unix fake-Deno harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var root = TempArea.Create("instruction-surface-approval");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/instruction-surface","version":"0.1.0"}""", budget.Token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """{"extensions":{"InstructionSurface":[{"pattern":"**/TASKS.md"}]}}""", budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token);
        var id = Path.GetFileName(root.Path);

        Assert.Empty(harness.Manager.GetInstructionSurfacePatterns());
        await harness.Manager.ApproveAsync(id, budget.Token);
        Assert.Equal(["**/TASKS.md"], harness.Manager.GetInstructionSurfacePatterns());
        await harness.Manager.RevokeAsync(id, budget.Token);
        Assert.Empty(harness.Manager.GetInstructionSurfacePatterns());
    }
}
