using System.Text.Json;
using Maieutics.Control;
using Maieutics.Plugins;
using Maieutics.Agent;

namespace Maieutics.Product.Tests;

public sealed class PluginAgentHookTests
{
    [Theory(Timeout = 60_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyCurrentApprovedExportsReceiveAuthorizedContent(bool content, bool reload)
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("agent-hooks");
        await using var approvals = TempArea.Create("agent-approvals");
        await WritePluginAsync(root.Path, content
            ? """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"contentReadAll":true,"agentHooks":{"main":["AgentToolPreInvoke","AgentToolPostInvoke"]}}}"""
            : """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"agentHooks":{"main":["AgentToolPreInvoke","AgentToolPostInvoke"]}}}""", budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        var manager = harness.Manager;
        var id = Path.GetFileName(root.Path);
        Register(manager, "unrelated", 0);
        Assert.Null(manager.CaptureAgentHooks());
        Register(manager, id, 0);
        var hook = manager.CaptureAgentHooks();
        Assert.NotNull(hook);
        Register(manager, id, 0);
        using var secret = JsonDocument.Parse("""{"private":42}""");
        var before = new AgentLifecycleEvent("tool.before", Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "read", secret.RootElement);
        var pending = hook(before, budget.Token);
        var invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        var request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal(content, request.TryGetProperty("arguments", out _));
        Assert.False(request.TryGetProperty("result", out _));
        Reply(manager, invoke, """{"value":{"allow":true}}""");
        Assert.True(await pending);
        pending = hook(before with { Event = "tool.after", Status = "succeeded", Result = secret.RootElement }, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal(content, request.TryGetProperty("arguments", out _));
        Assert.Equal(content, request.TryGetProperty("result", out _));
        Reply(manager, invoke, """{"value":null}""");
        Assert.True(await pending);
        pending = hook(before, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Reply(manager, invoke, """{"value":{"allow":false}}""");
        Assert.False(await pending);
        pending = hook(before, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        if (reload) Register(manager, id, 1);
        else await manager.RevokeAsync(id, budget.Token);
        Reply(manager, invoke, """{"value":{"allow":true}}""");
        Assert.True(await pending);
        Assert.True(await hook(before, budget.Token));
        Assert.Equal(reload, manager.CaptureAgentHooks() is not null);
    }

    [Fact(Timeout = 60_000)]
    public async Task ApprovedWorkerCannotAddHooksWithoutDeclarationApproval()
    {
        RequireSimulatedHost();
        var token = TestContext.Current.CancellationToken;
        await using var root = TempArea.Create("agent-hooks");
        await using var approvals = TempArea.Create("agent-approvals");
        await WritePluginAsync(root.Path, """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, token,
            SeedApprovals(root.Path, approvals.Path));
        Register(harness.Manager, Path.GetFileName(root.Path), 0);
        Assert.Null(harness.Manager.CaptureAgentHooks());
    }

    private static void Register(PluginHostManager manager, string id, int epoch) => manager.HandleHostMessage(
        JsonSerializer.Serialize(new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, null,
            JsonSerializer.SerializeToElement(new
            {
                plugins = new[] { new { pluginId = id, exportName = "main",
                    extensionPoints = new[] { "AgentToolPreInvoke", "AgentToolPostInvoke", "AgentToolPreInvoke" } } },
                reloadEpochs = new Dictionary<string, int> { [id] = epoch }
            })),
            ReplControlJsonContext.Default.ReplEnvelope));

    private static CancellationTokenSource Budget(CancellationToken token)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        return budget;
    }

    private static string SeedApprovals(string root, string area)
    {
        var path = Path.Combine(area, "approvals.json");
        File.Move(PluginApprovalSeeds.SeedLocalPlugins(root), path);
        return path;
    }

    private static void RequireSimulatedHost()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated host uses the Unix fake-Deno harness.");
    }

    private static async Task WritePluginAsync(string root, string manifest, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"), """{"name":"@test/prompts","version":"0.1.0"}""", token);
        await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"), manifest, token);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const value = 1;", token);
    }

    private static async Task<ReplEnvelope> ReadInvokeAsync(PluginHostInvokeTests.HostHarness harness, string point, CancellationToken token)
    {
        var json = await harness.Host.ReadSentAsync(token);
        var envelope = JsonSerializer.Deserialize(json, ReplControlJsonContext.Default.ReplEnvelope) ??
            throw new InvalidOperationException("Missing host invoke envelope.");
        Assert.Equal(ReplMessageType.HostInvoke, envelope.Type);
        Assert.Equal(point, envelope.Payload?.GetProperty("extensionPoint").GetString());
        return envelope;
    }

    private static void Reply(PluginHostManager manager, ReplEnvelope invoke, string json, bool error = false)
    {
        using var payload = JsonDocument.Parse(json);
        manager.HandleHostMessage(JsonSerializer.Serialize(new ReplEnvelope(1,
            error ? ReplMessageType.HostInvokeError : ReplMessageType.HostInvokeResult, invoke.CorrelationId, payload.RootElement),
            ReplControlJsonContext.Default.ReplEnvelope));
    }
}
