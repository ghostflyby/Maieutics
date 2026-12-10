using Maieutics.Agent;
using Maieutics.Frontend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics.Product.Tests;

/// <summary>The composition root's subagent configuration (ADR 0030): one level of child runs
/// is the default so subagent output is visible out of the box, while an explicitly configured
/// depth — including zero, which disables spawning — still wins.</summary>
public sealed class SubagentHostConfigurationTests
{
    [Fact]
    public void MissingDepthDefaultsToOneLevelWithTheDisplaySink()
    {
        var options = Assert.IsType<AgentSubagentOptions>(Resolve());
        Assert.Equal(1, options.MaxDepth);
        Assert.IsType<SubagentEventBuffer>(options.EventSink);
    }

    [Fact]
    public void ExplicitDepthWinsIncludingZero()
    {
        var configured = Assert.IsType<AgentSubagentOptions>(
            Resolve(("Maieutics:Agent:Subagents:MaxDepth", "2")));
        Assert.Equal(2, configured.MaxDepth);
        Assert.Null(Resolve(("Maieutics:Agent:Subagents:MaxDepth", "0")));
    }

    [Fact]
    public void MalformedDepthFailsClosedInsteadOfEnablingTheDefault()
    {
        Assert.Null(Resolve(("Maieutics:Agent:Subagents:MaxDepth", "many")));
        Assert.Null(Resolve(("Maieutics:Agent:Subagents:MaxDepth", "-1")));
    }

    private static AgentSubagentOptions? Resolve(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting =>
                new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<SubagentEventBuffer>();
        using var provider = services.BuildServiceProvider();
        return MaieuticsHost.CreateSubagentOptions(provider);
    }
}
