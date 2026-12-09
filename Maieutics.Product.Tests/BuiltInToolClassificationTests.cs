using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;

namespace Maieutics.Product.Tests;

/// <summary>Every model-callable built-in tool declares an approval classification, and the
/// MCP annotations map onto the same provider-neutral shape (docs/permissions-and-sandbox.md
/// §3.1). The gate itself and its policy behavior are covered by the Agent approval tests.</summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class BuiltInToolClassificationTests
{
    [Theory]
    [InlineData("read_text", true, false)]
    [InlineData("list_resources", true, false)]
    [InlineData("object_fetch", true, false)]
    [InlineData("terminal_snapshot", true, false)]
    [InlineData("write_text", false, false)]
    [InlineData("repl_execute", false, false)]
    [InlineData("terminal_run", false, false)]
    [InlineData("apply_patch", false, true)]
    [InlineData("ide_debug_control", false, true)]
    public void BuiltInToolsDeclareTheirClassification(string name, bool readOnly, bool destructive)
    {
        Assert.Equal(new AgentToolClassification(readOnly, destructive), BuiltInToolClassifications.For(name));
    }

    [Fact]
    public void AnUnclassifiedBuiltInToolFailsAtConstruction()
    {
        Assert.Throws<InvalidOperationException>(() => BuiltInToolClassifications.For("unclassified_tool"));
    }

    [Fact]
    public void McpAnnotationsMapOntoTheClassification()
    {
        // Unannotated tools are conservatively destructive, matching plugin tools.
        Assert.Equal(
            new AgentToolClassification(ReadOnly: false, Destructive: true),
            McpServerGeneration.McpConnectionGeneration.Classify(null));
        Assert.Equal(
            new AgentToolClassification(ReadOnly: false, Destructive: true),
            McpServerGeneration.McpConnectionGeneration.Classify(new ToolAnnotations()));
        Assert.Equal(
            new AgentToolClassification(ReadOnly: true, Destructive: false),
            McpServerGeneration.McpConnectionGeneration.Classify(new ToolAnnotations { ReadOnlyHint = true }));
        Assert.Equal(
            new AgentToolClassification(ReadOnly: false, Destructive: false),
            McpServerGeneration.McpConnectionGeneration.Classify(
                new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false }));
        Assert.Equal(
            new AgentToolClassification(ReadOnly: false, Destructive: true),
            McpServerGeneration.McpConnectionGeneration.Classify(
                new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true }));
    }

    [Fact(Timeout = 30_000)]
    public async Task EveryExposedBuiltInToolCarriesAClassification()
    {
        await using var area = TempArea.Create("builtin-classification");
        var configurationFile = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(configurationFile, "{}", TestContext.Current.CancellationToken);
        await using var host = TestMaieuticsHost
            .CreateApplicationBuilder(["--config", configurationFile])
            .Build();

        var tools = host.Services.GetRequiredService<IReadOnlyList<AIFunction>>()
            .Concat(host.Services.GetRequiredService<TerminalFunctions>().Functions)
            .Concat(host.Services.GetRequiredService<IdeToolFamily>().Tools);

        foreach (var tool in tools)
        {
            Assert.NotNull(AgentToolClassification.From(tool));
            Assert.Equal(BuiltInToolClassifications.For(tool.Name), AgentToolClassification.From(tool));
        }
    }
}
