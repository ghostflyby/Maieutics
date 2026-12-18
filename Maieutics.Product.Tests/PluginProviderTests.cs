using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Maieutics.Product.Tests.PluginProviderFixture;

namespace Maieutics.Product.Tests;

public sealed class PluginProviderTests
{
    [Fact(Timeout = 60_000)]
    public async Task CatalogAndReadsShareApprovalLimitsAndGeneration()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("plugin-resources");
        await using var approvals = TempArea.Create("provider-approvals");
        await WritePluginAsync(root.Path, """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{"ResourceProvider":[
                {"provider":"main","scheme":"issue"},{"provider":"main","scheme":"file"},
                {"provider":"main","scheme":"memory"},{"provider":"main","scheme":"https"},
                {"provider":"main","scheme":"duplicate"},{"provider":"main","scheme":"DUPLICATE"},
                {"provider":"missing","scheme":"absent"}]}}
            """, budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        var manager = harness.Manager;
        var id = Path.GetFileName(root.Path);
        ResourceRegistry? registry = null;
        // The provider receives a lazily read registry that is assigned immediately after construction.
        // ReSharper disable once AccessToModifiedClosure
        var provider = new PluginResourceProvider(() => manager,
            () => registry ?? throw new InvalidOperationException());
        registry = new ResourceRegistry([provider]);
        Assert.Empty(provider.Claims);
        Register(manager, id, 0);
        Assert.Equal("issue", Assert.Single(provider.Claims).Scheme);
        const string uri = "issue://repo/123";
        Assert.Same(provider, registry.Resolve(new Uri(uri)));
        var listing = provider.ListAsync(budget.Token);
        var call = await ReadInvokeAsync(harness, "ResourceProvider", budget.Token);
        Reply(manager, call, """{"value":{"resources":[{"uri":"issue://repo/123"},{"uri":"file:///tmp"},{"uri":"other://repo/456"}]}}""");
        Assert.Equal(uri, Assert.Single(await listing).Uri);
        var reading = provider.ReadAsync(uri, new(3), budget.Token).AsTask();
        call = await ReadInvokeAsync(harness, "ResourceProvider", budget.Token);
        Assert.Equal(3, call.Payload?.GetProperty("request").GetProperty("maxBytes").GetInt32());
        Reply(manager, call, """{"value":{"base64":"YWJj","mimeType":"text/plain"}}""");
        await using var body = (await reading).Content;
        Assert.Equal(97, body.ReadByte());
        reading = provider.ReadAsync(uri, new(1), budget.Token).AsTask();
        call = await ReadInvokeAsync(harness, "ResourceProvider", budget.Token);
        Reply(manager, call, """{"value":{"text":"你好"}}""");
        Assert.Equal("resource_too_large", (await Assert.ThrowsAsync<ResourceException>(() => reading)).Code);
        reading = provider.ReadAsync(uri, new(1), budget.Token).AsTask();
        call = await ReadInvokeAsync(harness, "ResourceProvider", budget.Token);
        Reply(manager, call, """{"value":{"base64":"Y W I ="}}""");
        Assert.Equal("resource_too_large", (await Assert.ThrowsAsync<ResourceException>(() => reading)).Code);
        reading = provider.ReadAsync(uri, new(10), budget.Token).AsTask();
        call = await ReadInvokeAsync(harness, "ResourceProvider", budget.Token);
        Register(manager, id, 1);
        Reply(manager, call, """{"value":{"text":"stale"}}""");
        await Assert.ThrowsAsync<ResourceException>(() => reading);
        await manager.RevokeAsync(id, budget.Token);
        Assert.Null(registry.Resolve(new Uri(uri)));
    }

    [Fact(Timeout = 60_000)]
    public async Task CommandsAndContextRespectSelectionSessionAndReload()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("plugin-composer");
        await using var approvals = TempArea.Create("composer-approvals");
        await WritePluginAsync(root.Path, """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{
              "Command":[{"provider":"main","name":"review"},{"provider":"main","name":"compact"},
                         {"provider":"main","name":"duplicate"},{"provider":"main","name":"duplicate"}],
              "ContextProvider":[{"provider":"main","name":"issue"}]}}
            """, budget.Token);
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path));
        var manager = harness.Manager;
        var id = Path.GetFileName(root.Path);
        Register(manager, id, 0);
        await using var sessions = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(new StubChatClient(), new AgentSessionOptions())),
            familiesRoot: null, storeFactory: null, NullLogger<MaieuticsAgentSessionManager>.Instance);
        var service = new FrontendSessionService(sessions, new MaieuticsCommandExecutor(sessions, null, null, null, null, manager),
            new FrontendDenoReplPresentationRouter(), NullLogger<FrontendSessionService>.Instance);
        var session = sessions.Id;
        var sid = session.Value.ToString("N");
        Assert.Equal("review", Assert.Single(manager.Providers("Command")).Name);
        var discovery = await service.CompleteAsync(new("/", 1, sid), budget.Token);
        Assert.Contains("/review", discovery.Matches);
        Assert.Contains("/compact", discovery.Matches);
        Assert.False(service.IsCommand("/other"));
        Assert.True(service.IsCommand(" /review 42"));
        var completing = service.CompleteAsync(new("/review pr", 10, sid), budget.Token);
        var call = await ReadInvokeAsync(harness, "Command", budget.Token);
        Assert.Equal("pr", call.Payload?.GetProperty("request").GetProperty("input").GetString());
        Reply(manager, call, """{"value":{"matches":["project","project"]}}""");
        var answer = await completing;
        Assert.Equal(8, answer.TokenStart);
        Assert.Equal("project", Assert.Single(answer.Matches));
        var execution = service.ExecuteCommandAsync("/review project", session, budget.Token);
        call = await ReadInvokeAsync(harness, "Command", budget.Token);
        Assert.Equal(sid, call.Payload?.GetProperty("request").GetProperty("sessionId").GetString());
        Reply(manager, call, """{"value":{"markdown":"reviewed"}}""");
        Assert.Equal("reviewed", (await execution).Markdown);
        Assert.Equal("@issue/", Assert.Single((await service.CompleteAsync(new("@i", 2, sid), budget.Token)).Matches));
        completing = service.CompleteAsync(new("@issue/1", 8, sid), budget.Token);
        call = await ReadInvokeAsync(harness, "ContextProvider", budget.Token);
        Reply(manager, call, """{"value":{"matches":["123"]}}""");
        var reference = Assert.Single((await completing).Attachments ?? []);
        var submission = FrontendTurnSubmission.Create(null, new("", [reference]));
        var other = sessions.StartNew().Value.ToString("N");
        await Assert.ThrowsAsync<FrontendFailureException>(() => service.StartSubmissionAsync(other, submission, budget.Token));
        var resolution = service.StartSubmissionAsync(sid, submission, budget.Token);
        call = await ReadInvokeAsync(harness, "ContextProvider", budget.Token);
        Assert.Equal("resolve", call.Payload?.GetProperty("request").GetProperty("operation").GetString());
        Register(manager, id, 1);
        Reply(manager, call, """{"value":{"text":"stale"}}""");
        await Assert.ThrowsAsync<FrontendFailureException>(() => resolution);
        await Assert.ThrowsAsync<FrontendFailureException>(() => service.StartSubmissionAsync(sid, submission, budget.Token));
        await manager.RevokeAsync(id, budget.Token);
        Assert.False(service.IsCommand("/review 42"));
    }

    [Fact(Timeout = 60_000)]
    public async Task CommandDeadlineCancelsOnlyTheOriginalWorkerCall()
    {
        RequireSimulatedHost();
        using var budget = Budget(TestContext.Current.CancellationToken);
        await using var root = TempArea.Create("plugin-deadline");
        await using var approvals = TempArea.Create("deadline-approvals");
        await WritePluginAsync(root.Path, """
            {"entrypoints":{"worker":{"main":["./mod.ts"]}},"extensions":{
              "Command":[{"provider":"main","name":"review"}]}}
            """, budget.Token);
        var clock = new FakeTimeProvider();
        await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, budget.Token,
            SeedApprovals(root.Path, approvals.Path), clock);
        var manager = harness.Manager;
        Register(manager, Path.GetFileName(root.Path), 0);
        var command = new MaieuticsCommandExecutor(null, null, null, null, null, manager);
        var execution = command.ExecuteAsync("/review", null, budget.Token);
        var call = await ReadInvokeAsync(harness, "Command", budget.Token);
        var id = call.Payload?.GetProperty("request").GetProperty("callId").GetString();
        Assert.NotNull(id);
        clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<MaieuticsCommandException>(() => execution);
        var cancel = JsonSerializer.Deserialize(await harness.Host.ReadSentAsync(budget.Token),
            ReplControlJsonContext.Default.ReplEnvelope);
        Assert.Equal(ReplMessageType.HostInvokeCancel, cancel?.Type);
        Assert.Equal(id, cancel?.Payload?.GetProperty("callId").GetString());
        Reply(manager, call, """{"value":{"markdown":"late"}}""");
        execution = command.ExecuteAsync("/review", null, budget.Token);
        call = await ReadInvokeAsync(harness, "Command", budget.Token);
        Reply(manager, call, """{"value":{"markdown":"ok"}}""");
        Assert.Equal("ok", (await execution).Markdown);
    }

    private static void Register(PluginHostManager manager, string id, int epoch) => manager.HandleHostMessage(
        JsonSerializer.Serialize(new ReplEnvelope(1, ReplMessageType.ExtensionRegistry, null,
            JsonSerializer.SerializeToElement(new
            {
                plugins = new[] { new { pluginId = id, exportName = "main",
                    extensionPoints = new[] { "Command", "ContextProvider", "ResourceProvider" } } },
                reloadEpochs = new Dictionary<string, int> { [id] = epoch }
            })),
            ReplControlJsonContext.Default.ReplEnvelope));
}
