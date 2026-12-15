using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

public sealed class PluginSystemPromptTests
{
    [Fact(Timeout = 60_000)]
    public async Task StaticInstructionsRequireApprovalAndDeclarationChangesRevokeTheirEffect()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-static");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path, """{"extensions":{"SystemPrompt":[{"name":"style","content":"first"}]}}""", budget.Token);
        var clock = new FakeTimeProvider();
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            Path.Combine(approvals.Path, "approvals.json"), clock);
        var host = harness.Manager;
        host.StopPluginWatcher();
        var id = Path.GetFileName(root.Path);
        Assert.Empty(await host.GetSystemPromptsAsync(budget.Token));
        await host.ApproveAsync(id, budget.Token);
        var captured = await host.GetSystemPromptsAsync(budget.Token);
        Assert.Equal("first", Assert.Single(captured).Content);

        var reloaded = host.ReloadApplied;
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """{"extensions":{"SystemPrompt":[{"name":"style","content":"first","appliesTo":{"tools":["read_text"]}}]}}""", budget.Token);
        host.OnPluginFileChanged(host, new FileSystemEventArgs(WatcherChangeTypes.Changed, root.Path, "maieutics.json"));
        await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(host, clock, reloaded, budget.Token);
        Assert.Empty(await host.GetSystemPromptsAsync(budget.Token));
        Assert.Equal("first", Assert.Single(captured).Content);
        await host.ApproveAsync(id, budget.Token);
        var reapplied = Assert.Single(await host.GetSystemPromptsAsync(budget.Token));
        Assert.Equal("first", reapplied.Content);
        Assert.Equal(["read_text"], reapplied.AppliesTo?.Tools);

        reloaded = host.ReloadApplied;
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"),
            """{"extensions":{"SystemPrompt":[{"name":"style","content":"first","phase":"workspace","priority":5}]}}""",
            budget.Token);
        host.OnPluginFileChanged(host, new FileSystemEventArgs(WatcherChangeTypes.Changed, root.Path, "maieutics.json"));
        await PluginWatcherTestWaits.AwaitReloadAppliedByAdvancingAsync(host, clock, reloaded, budget.Token);
        Assert.Empty(await host.GetSystemPromptsAsync(budget.Token));
        Assert.Equal(PluginApprovalState.PendingApproval,
            Assert.Single(host.ListPluginApprovals(), plugin => plugin.PluginId == id).State);
        await host.ApproveAsync(id, budget.Token);
        var placed = Assert.Single(await host.GetSystemPromptsAsync(budget.Token));
        Assert.Equal(PromptPhase.Workspace, placed.Phase);
        Assert.Equal(5, placed.Priority);

        await host.RevokeAsync(id, budget.Token);
        Assert.Empty(await host.GetSystemPromptsAsync(budget.Token));
        await host.StopAsync(budget.Token);
        Assert.Empty(await host.GetSystemPromptsAsync(budget.Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task ContributionGateHidesPluginPromptsUntilReenabled()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-gate");
        await using var approvals = TempArea.Create("system-prompt-gate-approvals");
        await WritePluginAsync(
            root.Path, """{"extensions":{"SystemPrompt":[{"name":"style","content":"first"}]}}""", budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            Path.Combine(approvals.Path, "approvals.json"), new FakeTimeProvider());
        var id = Path.GetFileName(root.Path);
        await harness.Manager.ApproveAsync(id, budget.Token);
        var catalog = harness.Manager;
        Assert.Equal("first", Assert.Single(await catalog.GetSystemPromptsAsync(budget.Token)).Content);

        harness.Manager.SetContributionsEnabled(false);
        Assert.Empty(await catalog.GetSystemPromptsAsync(budget.Token));

        harness.Manager.SetContributionsEnabled(true);
        Assert.Equal("first", Assert.Single(await catalog.GetSystemPromptsAsync(budget.Token)).Content);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerHooksRequireAnApprovedProviderDeclarationAndReturnFreshInstructions(bool declared)
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-worker");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path, declared
            ? """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"SystemPrompt":[{"provider":"main"}]}}"""
            : """{"entrypoints":{"worker":{"main":["./mod.ts"]}}}""", budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        // An explicit provider must also work before its cold worker's first registry frame.
        if (!declared) Register(harness.Manager, Path.GetFileName(root.Path));
        var acquiring = harness.Manager.GetSystemPromptsAsync(budget.Token);
        if (!declared)
        {
            Assert.Empty(await acquiring.WaitAsync(budget.Token));
            return;
        }
        var invoke = await ReadInvokeAsync(harness, budget.Token);
        var request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException("Missing hook context.");
        Assert.True(request.TryGetProperty("workspaceRoot", out _));
        Assert.Equal("root", request.GetProperty("runKind").GetString());
        Assert.Equal(JsonValueKind.Object, request.GetProperty("options").ValueKind);
        Assert.Empty(request.GetProperty("tools").EnumerateArray());
        Reply(harness.Manager, invoke, """{"value":[{"name":"style","content":"generated"}]}""");
        var captured = await acquiring.WaitAsync(budget.Token);
        Assert.Equal("generated", Assert.Single(captured).Content);

        var next = harness.Manager.GetSystemPromptsAsync(budget.Token);
        invoke = await ReadInvokeAsync(harness, budget.Token);
        Reply(harness.Manager, invoke, """{"code":"expected_failure","message":"failed"}""", error: true);
        Assert.Empty(await next.WaitAsync(budget.Token));
        Assert.Equal("generated", Assert.Single(captured).Content);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkerHooksReceiveTheStructuredRunContext()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-context");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"SystemPrompt":[{"provider":"main","phase":"workspace","priority":3,"appliesTo":{"runKinds":["root"]}}]}}""",
            budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        var id = Path.GetFileName(root.Path);
        Register(harness.Manager, id);
        var readText = Microsoft.Extensions.AI.AIFunctionFactory.Create(
            (string uri) => uri, new Microsoft.Extensions.AI.AIFunctionFactoryOptions { Name = "read_text" });
        var context = PromptComposeContext.Create(
            new AgentPromptComposeRequest(
                AgentSessionId.Create(),
                AgentRunKind.Root,
                [readText],
                AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling,
                AgentOutputTarget.Human(images: true),
                null),
            "/workspace",
            new HashSet<string>(["Tool"], StringComparer.Ordinal));
        var acquiring = harness.Manager.GetSystemPromptsAsync(
            context,
            JsonSerializer.SerializeToElement(new { marker = "value" }),
            budget.Token);
        var invoke = await ReadInvokeAsync(harness, budget.Token);
        var request = invoke.Payload?.GetProperty("request") ?? throw new InvalidOperationException("Missing hook context.");
        Assert.Equal("/workspace", request.GetProperty("workspaceRoot").GetString());
        Assert.Equal("root", request.GetProperty("runKind").GetString());
        Assert.Equal("human", request.GetProperty("outputTarget").GetProperty("kind").GetString());
        Assert.True(request.GetProperty("outputTarget").GetProperty("media").GetProperty("image").GetBoolean());
        Assert.Contains("read_text", request.GetProperty("tools").EnumerateArray().Select(static item => item.GetString()));
        Assert.Contains("functionCalling",
            request.GetProperty("capabilities").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal("value", request.GetProperty("options").GetProperty("marker").GetString());
        Reply(harness.Manager, invoke, """{"value":[{"name":"style","content":"generated"}]}""");
        var captured = await acquiring.WaitAsync(budget.Token);
        var capturedEntry = Assert.Single(captured);
        Assert.Equal("generated", capturedEntry.Content);
        Assert.Equal(PromptPhase.Workspace, capturedEntry.Phase);
        Assert.Equal(3, capturedEntry.Priority);
        Assert.Equal([AgentRunKind.Root], capturedEntry.AppliesTo?.RunKinds);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHookRacingRevocationOrCancellationCannotPublishItsResult(bool cancel)
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        await using var root = TempArea.Create("system-prompt-race");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"SystemPrompt":[{"provider":"main"}]}}""", budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        var id = Path.GetFileName(root.Path);
        Register(harness.Manager, id);
        var acquiring = harness.Manager.GetSystemPromptsAsync(caller.Token);
        var invoke = await ReadInvokeAsync(harness, budget.Token);
        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        }
        else
        {
            await harness.Manager.RevokeAsync(id, budget.Token);
            Reply(harness.Manager, invoke, """{"value":[{"name":"stale","content":"must not publish"}]}""");
            Assert.Empty(await acquiring.WaitAsync(budget.Token));
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DisposedWaitResourcesAreUnavailableWithoutLatchingFailureOrHidingCancellation()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-disposed");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path,
            """{"extensions":{"SystemPrompt":[{"name":"one","content":"active"}]}}""", budget.Token);
        var clock = new DisposedTimerTimeProvider();
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path), clock);
        clock.ThrowOnTimerCreation = true;
        try
        {
            Assert.Empty(await harness.Manager.GetSystemPromptsAsync(budget.Token));
        }
        finally { clock.ThrowOnTimerCreation = false; }
        Assert.Equal("active", Assert.Single(await harness.Manager.GetSystemPromptsAsync(budget.Token)).Content);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Manager.GetSystemPromptsAsync(canceled.Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task AllWorkerProvidersShareOneCollectionBudget()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("system-prompt-budget");
        await using var approvals = TempArea.Create("system-prompt-approvals");
        await WritePluginAsync(root.Path,
            """{"entrypoints":{"worker":{"main":["./mod.ts"],"second":["./mod.ts"]}},"extensions":{"SystemPrompt":[{"provider":"main"},{"provider":"second"}]}}""", budget.Token);
        var clock = new FakeTimeProvider();
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path), clock);
        Register(harness.Manager, Path.GetFileName(root.Path), "main", "second");
        var acquiring = harness.Manager.GetSystemPromptsAsync(budget.Token);
        var first = await ReadInvokeAsync(harness, budget.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        Reply(harness.Manager, first, """{"value":[{"name":"first","content":"completed"}]}""");
        _ = await ReadInvokeAsync(harness, budget.Token);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("completed", Assert.Single(await acquiring.WaitAsync(budget.Token)).Content);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData("[{\"name\":\"bad name\",\"content\":\"text\"}]")]
    [InlineData("[{\"name\":\"a\",\"content\":\"x\"},{\"name\":\"a\",\"content\":\"y\"}]")]
    public void MalformedInstructionSetsAreRejectedAtomically(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.False(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var entries, out var error));
        Assert.Empty(entries);
        Assert.NotNull(error);
    }

    [Fact]
    public void AdditiveWireFieldsAreToleratedAndInstructionTextRemainsLiteral()
    {
        var context = JsonSerializer.Deserialize("""{"workspaceRoot":"/work","future":true}""",
            ReplControlJsonContext.Default.SystemPromptInvokePayload);
        Assert.Equal("/work", context?.WorkspaceRoot);
        using var document = JsonDocument.Parse("""[{"name":"style","content":"${env.SECRET}"}]""");
        Assert.True(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var entries, out var error), error);
        Assert.Equal("${env.SECRET}", Assert.Single(entries).Content);
    }

    [Theory]
    [InlineData("""{"appliesTo":{"tools":[]}}""")]
    [InlineData("""{"appliesTo":{"extensions":"Tool"}}""")]
    [InlineData("""{"appliesTo":{"unknown":["tool"]}}""")]
    [InlineData("""{"appliesTO":{"tools":["read_text"]}}""")]
    public void MalformedApplicabilityRejectsTheWholeStaticSet(string fields)
    {
        using var document = JsonDocument.Parse("[{\"name\":\"style\",\"content\":\"text\"," + fields[1..^1] + "}]");
        Assert.False(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var entries, out _,
            PromptPhase.Capabilities));
        Assert.Empty(entries);
    }

    [Fact]
    public void StaticAndWorkerApplicabilityBothParse()
    {
        using var document = JsonDocument.Parse("""[{"name":"style","content":"text","appliesTo":{"tools":["read_text"]}}]""");
        Assert.True(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var entries, out _,
            PromptPhase.Capabilities));
        Assert.Equal(["read_text"], Assert.Single(entries).AppliesTo?.Tools);
        Assert.True(SystemPromptContributionKind.TryRead(document.RootElement, "p", out var workerEntries, out _));
        Assert.Equal(["read_text"], Assert.Single(workerEntries).AppliesTo?.Tools);
    }

    [Fact]
    public void OversizedInstructionsAreRejectedAndPromptChangesAlterTheApprovalFingerprint()
    {
        var payload = JsonSerializer.SerializeToElement(new[] { new { name = "large", content = new string('x', 16_385) } });
        Assert.False(SystemPromptContributionKind.TryRead(payload, "p", out var entries, out _));
        Assert.Empty(entries);
        using var root = TempArea.Create("system-prompt-fingerprint");
        File.WriteAllText(Path.Combine(root.Path, "deno.json"), """{"name":"@test/prompts","version":"0.1.0"}""");
        var manifest = Path.Combine(root.Path, "maieutics.json");
        File.WriteAllText(manifest, """{"extensions":{"systemprompt":[{"name":"style","content":"first"}]}}""");
        Assert.True(PluginManifest.TryLoad(root.Path, out var first, out var failure), failure);
        File.WriteAllText(manifest, """{"extensions":{"SystemPrompt":[{"name":"style","content":"second"}]}}""");
        Assert.True(PluginManifest.TryLoad(root.Path, out var second, out failure), failure);
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(first), PluginDeclarationFingerprint.Compute(second));
        File.WriteAllText(manifest, """{"extensions":{"SystemPrompt":[{"name":"style","content":"second","appliesTo":{"tools":["read_text"]}}]}}""");
        Assert.True(PluginManifest.TryLoad(root.Path, out var scoped, out failure), failure);
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(second), PluginDeclarationFingerprint.Compute(scoped));
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(first));
    }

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

    private sealed class DisposedTimerTimeProvider : TimeProvider
    {
        internal bool ThrowOnTimerCreation { get; set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (ThrowOnTimerCreation) throw new ObjectDisposedException("generation wait source");
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static async Task WritePluginAsync(string root, string manifest, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"), """{"name":"@test/prompts","version":"0.1.0"}""", token);
        await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"), manifest, token);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const value = 1;", token);
    }

    private static void Register(PluginHostManager manager, string id, params string[] exports) => manager.HandleHostMessage(
        JsonSerializer.Serialize(new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, null,
            JsonSerializer.SerializeToElement(new
            {
                plugins = (exports.Length == 0 ? ["main"] : exports)
                .Select(export => new { pluginId = id, exportName = export, extensionPoints = new[] { "SystemPrompt" } }).ToArray()
            })),
            ReplControlJsonContext.Default.ReplEnvelope));

    private static async Task<ReplEnvelope> ReadInvokeAsync(PluginHostInvokeTests.HostHarness harness, CancellationToken token)
    {
        var json = await harness.Host.ReadSentAsync(token);
        var envelope = JsonSerializer.Deserialize(json, ReplControlJsonContext.Default.ReplEnvelope) ??
            throw new InvalidOperationException("Missing host invoke envelope.");
        Assert.Equal(ReplMessageType.HostInvoke, envelope.Type);
        Assert.Equal("SystemPrompt", envelope.Payload?.GetProperty("extensionPoint").GetString());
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
