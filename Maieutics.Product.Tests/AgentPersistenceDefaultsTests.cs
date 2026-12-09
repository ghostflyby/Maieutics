using Maieutics.Commands;
using Maieutics.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Maieutics.Product.Tests;

/// <summary>Startup contract for default-on persistence: an absent section enables the
/// transcript and object stores, and each documented opt-out removes both before the host
/// starts. The flag is startup only, so the assertions inspect the built host's services
/// rather than a reloaded configuration snapshot.</summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class AgentPersistenceDefaultsTests
{
    [Fact]
    public void OptionsEnablePersistenceByDefault()
    {
        Assert.True(new MaieuticsAgentPersistenceOptions().Enabled);
    }

    [Fact(Timeout = 30_000)]
    public async Task AbsentConfigurationSectionEnablesPersistence()
    {
        await using var area = TempArea.Create("persistence-default");
        var builder = await CreateBuilderAsync(area.Path, "{}", [], TestContext.Current.CancellationToken);

        await using var host = builder.Build();

        Assert.True(host.Services.GetRequiredService<MaieuticsAgentPersistenceOptions>().Enabled);
        Assert.NotNull(host.Services.GetService<ObjectStore>());
        Assert.True(host.Services.GetRequiredService<MaieuticsAgentSessionManager>().PersistenceEnabled);
    }

    [Fact(Timeout = 30_000)]
    public async Task EphemeralFlagMapsToAnExplicitStartupOptOut()
    {
        await using var area = TempArea.Create("persistence-ephemeral");
        // The command line is the last configuration source, so the flag also wins over a
        // file that explicitly enables persistence.
        var builder = await CreateBuilderAsync(
            area.Path,
            """{ "Maieutics": { "Agent": { "Persistence": { "Enabled": true } } } }""",
            ["--ephemeral"],
            TestContext.Current.CancellationToken);

        Assert.Equal("false", builder.Configuration["Maieutics:Agent:Persistence:Enabled"]);
        await using var host = builder.Build();

        Assert.False(host.Services.GetRequiredService<MaieuticsAgentPersistenceOptions>().Enabled);
        Assert.Null(host.Services.GetService<ObjectStore>());
        Assert.False(host.Services.GetRequiredService<MaieuticsAgentSessionManager>().PersistenceEnabled);
    }

    [Fact(Timeout = 30_000)]
    public async Task ExplicitConfigurationOptOutDisablesPersistence()
    {
        await using var area = TempArea.Create("persistence-config-optout");
        var builder = await CreateBuilderAsync(
            area.Path,
            """{ "Maieutics": { "Agent": { "Persistence": { "Enabled": false } } } }""",
            [],
            TestContext.Current.CancellationToken);

        await using var host = builder.Build();

        Assert.False(host.Services.GetRequiredService<MaieuticsAgentPersistenceOptions>().Enabled);
        Assert.Null(host.Services.GetService<ObjectStore>());
        Assert.False(host.Services.GetRequiredService<MaieuticsAgentSessionManager>().PersistenceEnabled);
    }

    [Fact(Timeout = 30_000)]
    public async Task EnvironmentOptOutDisablesPersistence()
    {
        await using var area = TempArea.Create("persistence-environment-optout");
        const string variable = "Maieutics__Agent__Persistence__Enabled";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "false");
        try
        {
            var builder = await CreateBuilderAsync(area.Path, "{}", [], TestContext.Current.CancellationToken);

            await using var host = builder.Build();

            Assert.False(host.Services.GetRequiredService<MaieuticsAgentPersistenceOptions>().Enabled);
            Assert.Null(host.Services.GetService<ObjectStore>());
            Assert.False(host.Services.GetRequiredService<MaieuticsAgentSessionManager>().PersistenceEnabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    private static async Task<Microsoft.AspNetCore.Builder.WebApplicationBuilder> CreateBuilderAsync(
        string directory,
        string configurationBody,
        string[] extraArguments,
        CancellationToken cancellationToken)
    {
        var configurationFile = Path.Combine(directory, $"maieutics-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configurationFile, configurationBody, cancellationToken);
        return TestMaieuticsHost.CreateApplicationBuilder(["--config", configurationFile, .. extraArguments]);
    }
}
