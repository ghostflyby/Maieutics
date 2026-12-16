using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Plugins;
using static Maieutics.Product.Tests.PluginProviderFixture;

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
        var preInvoke = manager.CaptureToolPreInvokeHook();
        Assert.NotNull(preInvoke);
        Register(manager, id, 0);
        using var secret = JsonDocument.Parse("""{"private":42}""");
        var before = new AgentLifecycleEvent("tool.before", Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "read", secret.RootElement);
        var pending = preInvoke(before, budget.Token);
        var invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        var request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal(content, request.TryGetProperty("arguments", out _));
        Assert.False(request.TryGetProperty("result", out _));
        Reply(manager, invoke, """{"value":{"allow":true}}""");
        Assert.Equal(AgentToolPreInvokeAction.Allow, (await pending).Action);
        var postPending = hook(before with { Event = "tool.after", Status = "succeeded", Result = secret.RootElement }, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPostInvoke", budget.Token);
        request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException();
        Assert.Equal(content, request.TryGetProperty("arguments", out _));
        Assert.Equal(content, request.TryGetProperty("result", out _));
        Reply(manager, invoke, """{"value":null}""");
        Assert.True(await postPending);
        pending = preInvoke(before, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Reply(manager, invoke, """{"value":{"allow":false}}""");
        Assert.Equal(AgentToolPreInvokeAction.Deny, (await pending).Action);
        pending = preInvoke(before, budget.Token);
        invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        if (reload) Register(manager, id, 1);
        else await manager.RevokeAsync(id, budget.Token);
        Reply(manager, invoke, """{"value":{"allow":true}}""");
        Assert.Equal(AgentToolPreInvokeAction.Allow, (await pending).Action);
        Assert.Equal(AgentToolPreInvokeAction.Allow, (await preInvoke(before, budget.Token)).Action);
        Assert.Equal(reload, manager.CaptureAgentHooks() is not null);
        Assert.Equal(reload, manager.CaptureToolPreInvokeHook() is not null);
    }

    [Fact(Timeout = 60_000)]
    public async Task PreInvokeThreeWayDecisionCarriesAReason()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("agent-hook-escalation");
        await using var approvals = TempArea.Create("agent-hook-escalation-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"agentHooks":{"main":["AgentToolPreInvoke"]}}}""",
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        Register(harness.Manager, Path.GetFileName(root.Path), 0);
        var hook = harness.Manager.CaptureToolPreInvokeHook();
        Assert.NotNull(hook);
        var before = new AgentLifecycleEvent("tool.before", Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "read", default);
        var pending = hook(before, budget.Token);
        var invoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Reply(harness.Manager, invoke, """{"value":{"decision":"requireApproval","reason":"Review first."}}""");

        var decision = await pending;
        Assert.Equal(AgentToolPreInvokeAction.RequireApproval, decision.Action);
        Assert.Equal("Review first.", decision.Reason);
    }

    [Fact(Timeout = 60_000)]
    public async Task PreInvokeAggregatesDenyOverRequireApprovalOverAllow()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("agent-hook-aggregate");
        await using var approvals = TempArea.Create("agent-hook-aggregate-approvals");
        await WritePluginAsync(root.Path,
            """
            {"entrypoints":{"worker":{"main":["./mod.ts"],"other":["./mod.ts"]}},
             "inspections":{"agentHooks":{
               "main":["AgentToolPreInvoke"],"other":["AgentToolPreInvoke"]}}}
            """,
            budget.Token);

        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path));
        var id = Path.GetFileName(root.Path);
        harness.Manager.HandleHostMessage(
            JsonSerializer.Serialize(new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, null,
                JsonSerializer.SerializeToElement(new
                {
                    plugins = new[]
                    {
                        new
                        {
                            pluginId = id, exportName = "main",
                            extensionPoints = new[] { "AgentToolPreInvoke" }
                        },
                        new
                        {
                            pluginId = id, exportName = "other",
                            extensionPoints = new[] { "AgentToolPreInvoke" }
                        }
                    },
                    reloadEpochs = new Dictionary<string, int> { [id] = 0 }
                })),
                ReplControlJsonContext.Default.ReplEnvelope));
        var hook = harness.Manager.CaptureToolPreInvokeHook();
        Assert.NotNull(hook);
        var before = new AgentLifecycleEvent("tool.before", Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "read", default);

        var firstDecision = hook(before, budget.Token);
        var firstInvoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Assert.Equal("main", firstInvoke.Payload?.GetProperty("exportName").GetString());
        Reply(harness.Manager, firstInvoke, """{"value":{"decision":"allow"}}""");
        var secondInvoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Assert.Equal("other", secondInvoke.Payload?.GetProperty("exportName").GetString());
        Reply(harness.Manager, secondInvoke,
            """{"value":{"decision":"requireApproval","reason":"Review first."}}""");
        Assert.Equal(AgentToolPreInvokeAction.RequireApproval, (await firstDecision).Action);

        var secondDecision = hook(before, budget.Token);
        firstInvoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Reply(harness.Manager, firstInvoke, """{"value":{"decision":"requireApproval"}}""");
        secondInvoke = await ReadInvokeAsync(harness, "AgentToolPreInvoke", budget.Token);
        Reply(harness.Manager, secondInvoke,
            """{"value":{"decision":"deny","reason":"Blocked by the second hook."}}""");
        Assert.Equal(AgentToolPreInvokeAction.Deny, (await secondDecision).Action);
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

    [Fact(Timeout = 60_000)]
    public async Task CapturedPreInvokeIsSkippedAfterContributionsAreDisabled()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("agent-hook-disabled");
        await using var approvals = TempArea.Create("agent-hook-disabled-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"inspections":{"agentHooks":{"main":["AgentToolPreInvoke"]}}}""",
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(
            root.Path, budget.Token, SeedApprovals(root.Path, approvals.Path));
        Register(harness.Manager, Path.GetFileName(root.Path), 0);
        var hook = harness.Manager.CaptureToolPreInvokeHook();
        Assert.NotNull(hook);
        var before = new AgentLifecycleEvent("tool.before", Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "read", default);

        harness.Manager.SetContributionsEnabled(false);

        Assert.Equal(AgentToolPreInvokeAction.Allow, (await hook(before, budget.Token)).Action);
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

}
