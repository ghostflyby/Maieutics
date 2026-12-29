using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

public sealed class BuiltInPluginTests
{
    [Fact(Timeout = 60_000)]
    public async Task BuiltInPluginsUseTheReservedNamespaceAndNeedNoPersistedApproval()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host uses the Unix fake-Deno harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var approvals = TempArea.Create("builtin-plugin-approvals");
        var approvalsPath = Path.Combine(approvals.Path, "approvals.json");
        var module = new PluginHostModule(TestApplicationPaths.DenoModuleCache);
        Assert.True(File.Exists(Path.Combine(module.BuiltinPluginsDirectory, "agents-md", "maieutics.json")));
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-builtins-{Guid.NewGuid():N}"), budget.Token,
            approvalsPath, includeBuiltInPlugins: true);

        var builtIn = Assert.Single(harness.Manager.ListPluginApprovals(),
            static plugin => plugin.PluginId == "builtin:agents-md");
        Assert.Equal(PluginApprovalState.BuiltIn, builtIn.State);
        Assert.True(builtIn.IsBuiltIn);
        Assert.Equal(1, builtIn.WorkerCount);
        Assert.Contains("**/AGENTS.md", harness.Manager.GetInstructionSurfacePatterns());

        Assert.Contains("built in", await harness.Manager.ApproveAsync("builtin:agents-md", budget.Token));
        Assert.Contains("built in", await harness.Manager.RevokeAsync("builtin:agents-md", budget.Token));
        Assert.Equal(PluginApprovalState.BuiltIn,
            Assert.Single(harness.Manager.ListPluginApprovals(),
                static plugin => plugin.PluginId == "builtin:agents-md").State);
        Assert.False(File.Exists(approvalsPath), "built-in plugins are never written to the approval store");
    }

    [Fact(Timeout = 60_000)]
    public async Task DisabledBuiltInPluginWithdrawsItsProvidersAndInstructionSurface()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host uses the Unix fake-Deno harness.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        const string plugin = "builtin:agents-md";
        var disabledPlugins = new HashSet<string>(StringComparer.Ordinal);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-builtins-disabled-{Guid.NewGuid():N}"), budget.Token,
            includeBuiltInPlugins: true,
            pluginEnabledResolver: id => !disabledPlugins.Contains(id));
        Assert.Contains("**/AGENTS.md", harness.Manager.GetInstructionSurfacePatterns());

        void AssertProviderListed(bool expected)
        {
            var providers = harness.Manager.DescribeProviders();
            if (expected) Assert.Single(providers, item => item.Source == plugin);
            else Assert.DoesNotContain(providers, item => item.Source == plugin);
        }

        AssertProviderListed(true);
        disabledPlugins.Add(plugin);
        AssertProviderListed(false);
        harness.Manager.RefreshPluginEnablement();
        AssertProviderListed(false);
        Assert.Empty(harness.Manager.GetInstructionSurfacePatterns());
        var outcome = await harness.Manager.InvokeExtensionPointAsync(
            "builtin:agents-md", "main", Control.ReplExtensionPointName.SystemPrompt,
            request: null, budget.Token);
        Assert.True(outcome.IsError);
        Assert.Equal("plugin_disabled", outcome.Code);

        disabledPlugins.Remove(plugin);
        AssertProviderListed(false);
        harness.Manager.RefreshPluginEnablement();
        AssertProviderListed(true);
        Assert.Contains("**/AGENTS.md", harness.Manager.GetInstructionSurfacePatterns());
    }

    [Fact(Timeout = 30_000)]
    public async Task DiskPluginsCannotSpoofTheBuiltInNamespaceOrIdentity()
    {
        await using var root = TempArea.Create("builtin-plugin-spoof");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/spoof","version":"0.1.0"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """{"isBuiltIn":true}""",
            TestContext.Current.CancellationToken);

        Assert.True(PluginManifest.TryLoad(root.Path, out var descriptor, out var error), error);
        Assert.False(descriptor.IsBuiltIn);

        if (OperatingSystem.IsWindows()) return;
        var spoofDirectory = Path.Combine(root.Path, "builtin:spoof");
        Directory.CreateDirectory(spoofDirectory);
        await File.WriteAllTextAsync(Path.Combine(spoofDirectory, "maieutics.json"), "{}",
            TestContext.Current.CancellationToken);
        Assert.False(PluginManifest.TryLoad(spoofDirectory, out _, out var reservedError));
        Assert.Contains("reserved", reservedError, StringComparison.Ordinal);
    }
}
