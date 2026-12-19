using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using FakeHostWebSocket = Maieutics.Testing.TestWebSocket;

namespace Maieutics.Product.Tests;

/// <summary>
///     Extension point calls through the plugin host connection (ADR 0020 §7.2): the retired
///     <c>extension.invoke</c> protocol is replaced by the general <c>host.invoke</c>
///     request-response family. The kernel sends <c>host.invoke</c> with a correlation id, the
///     host invokes the plugin worker's <c>Remote&lt;T&gt;</c> surface in-process and answers
///     <c>host.invokeResult</c> / <c>host.invokeError</c> echoing that id, and the pending call
///     completes with the result or the typed failure. These tests cover the .NET send side
///     (envelope shape), the correlation through the host message switch, the failure path, the
///     invoke timeout, caller cancellation, and the host-disconnect failure — using the same
///     simulated-host seam (<see cref="PluginHostManager.AttachHostAsync"/> +
///     <see cref="PluginHostManager.HandleHostMessage"/>) the host derive tests use.
/// </summary>
public sealed class PluginHostInvokeTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    [Fact]
    public void InvokeEnvelopeSerializesCamelCaseWithCorrelationId()
    {
        var payload = new HostInvokePayload(
            "plugin-1",
            "./main",
            ReplExtensionPointName.McpDiscover,
            JsonSerializer.SerializeToElement(
                new DiscoverContextPayload("registry_update"),
                ReplControlJsonContext.Default.DiscoverContextPayload));

        var json = JsonSerializer.Serialize(
            new ReplEnvelope(
                1,
                ReplMessageType.HostInvoke,
                "c-1",
                JsonSerializer.SerializeToElement(
                    payload,
                    ReplControlJsonContext.Default.HostInvokePayload)),
            ReplControlJsonContext.Default.ReplEnvelope);

        Assert.Contains("\"host.invoke\"", json);
        Assert.Contains("\"correlationId\":\"c-1\"", json);
        Assert.Contains("\"pluginId\":\"plugin-1\"", json);
        Assert.Contains("\"exportName\":\"./main\"", json);
        Assert.Contains("\"extensionPoint\":\"McpDiscover\"", json);
        Assert.Contains("\"request\":{\"reason\":\"registry_update\"}", json);
    }

    [Fact(Timeout = 60_000)]
    public async Task InvokeSendsHostInvokeAndCompletesWithTheResult()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);

        var invoke = harness.Manager.InvokeExtensionPointAsync(
            "plugin-1",
            "./main",
            ReplExtensionPointName.McpDiscover,
            request: null,
            deadline.Token);
        Assert.False(invoke.IsCompleted, "a pending invoke waits for the host response");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        Assert.Contains("\"host.invoke\"", sent);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.False(string.IsNullOrWhiteSpace(envelope.CorrelationId));
        var payload = JsonSerializer.Deserialize(
            envelope.Payload?.GetRawText() ?? string.Empty,
            ReplControlJsonContext.Default.HostInvokePayload)!;
        Assert.Equal("plugin-1", payload.PluginId);
        Assert.Equal("./main", payload.ExportName);
        Assert.Equal(ReplExtensionPointName.McpDiscover, payload.ExtensionPoint);

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" + envelope.CorrelationId +
            "\",\"payload\":{\"value\":[{\"module\":\"npm:@maieutics/probe-server\"}]}}");

        var outcome = await invoke;
        Assert.False(outcome.IsError, outcome.Message);
        Assert.NotNull(outcome.Value);
        Assert.Equal(1, outcome.Value!.Value.GetArrayLength());
    }

    [Fact(Timeout = 60_000)]
    public async Task ActorBridgeSendsHostInvokeThroughTheRequesterWorker()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-actor-bridge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pluginsRoot);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "deno.json"),
                """
                {
                  "name": "@maieutics/probe",
                  "version": "0.1.0",
                  "exports": { "./main": "./mod.ts" },
                  "permissions": { "default": { "read": ["./"] } }
                }
                """,
                deadline.Token);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "maieutics.json"),
                """
                {
                  "isolation": "auto",
                  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
                  "ssrFragments": { "card": "./card.vue" }
                }
                """,
                deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};", deadline.Token);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "card.vue"),
                "<template><p>card</p></template>",
                deadline.Token);

            await using var harness = await CreateHarnessAsync(
                pluginsRoot,
                deadline.Token,
                approvalsPath: PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot));
            var pluginId = Path.GetFileName(pluginsRoot);
            var fragment = await harness.Manager.GetSsrFragmentAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(fragment);
            Assert.Equal("<template><p>card</p></template>", fragment.Source);
            var grant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(grant);
            var args = JsonDocument.Parse("[21]").RootElement.Clone();
            var unrelatedRegistry = JsonSerializer.Serialize(
                new ReplEnvelope(
                    1,
                    ReplMessageType.ExtensionRegistry,
                    Guid.NewGuid().ToString("N"),
                    JsonSerializer.SerializeToElement(
                        new ExtensionRegistryPayload(
                            [],
                            ReloadEpochs: new Dictionary<string, int>(StringComparer.Ordinal)
                            {
                                [pluginId] = 1,
                            }),
                        ReplControlJsonContext.Default.ExtensionRegistryPayload)),
                ReplControlJsonContext.Default.ReplEnvelope);
            harness.Manager.HandleHostMessage(unrelatedRegistry);
            harness.Manager.HandleHostMessage(unrelatedRegistry);
            var missingGrant = await harness.Manager.InvokeActorAsync(
                "missing-grant", pluginId, "@maieutics/probe/main", "math", "double", args, deadline.Token);
            Assert.True(missingGrant.IsError);
            Assert.Equal("actor_grant_invalid", missingGrant.Code);
            var wrongTarget = await harness.Manager.InvokeActorAsync(
                grant.Token, pluginId, "@maieutics/other/main", "math", "double", args, deadline.Token);
            Assert.True(wrongTarget.IsError);
            Assert.Equal("actor_forbidden", wrongTarget.Code);
            var call = harness.Manager.InvokeActorAsync(
                grant.Token,
                pluginId,
                "@maieutics/probe/main",
                "math",
                "double",
                args,
                deadline.Token);
            if (call.IsCompleted)
            {
                var early = await call;
                Assert.Fail($"actor bridge stopped before host.invoke: {early.Code}: {early.Message}");
            }

            var sent = await harness.Host.ReadSentAsync(deadline.Token);
            var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
            Assert.Equal(ReplMessageType.HostInvoke, envelope.Type);
            var payload = JsonSerializer.Deserialize(
                envelope.Payload?.GetRawText() ?? string.Empty,
                ReplControlJsonContext.Default.HostInvokePayload)!;
            Assert.Equal(pluginId, payload.PluginId);
            Assert.Equal("main", payload.ExportName);
            Assert.Equal("__maieuticsActorCall", payload.ExtensionPoint);
            Assert.Equal("@maieutics/probe/main", payload.Request!.Value.GetProperty("specifier").GetString());
            Assert.Equal("math", payload.Request.Value.GetProperty("actor").GetString());
            Assert.Equal("double", payload.Request.Value.GetProperty("method").GetString());
            Assert.Equal(21, payload.Request.Value.GetProperty("args")[0].GetInt32());
            Assert.Equal(32, payload.Request.Value.GetProperty("callId").GetString()?.Length);

            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" + envelope.CorrelationId +
                "\",\"payload\":{\"value\":{\"kind\":\"value\",\"value\":42}}}");
            var outcome = await call;
            Assert.False(outcome.IsError, outcome.Message);
            Assert.Equal("value", outcome.Value?.GetProperty("kind").GetString());
            Assert.Equal(42, outcome.Value?.GetProperty("value").GetInt32());
            var nullCall = harness.Manager.InvokeActorAsync(
                grant.Token, pluginId, "@maieutics/probe/main", "math", "double", args, deadline.Token);
            var nullSent = await harness.Host.ReadSentAsync(deadline.Token);
            var nullEnvelope = JsonSerializer.Deserialize(nullSent, ReplControlJsonContext.Default.ReplEnvelope)!;
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" +
                nullEnvelope.CorrelationId +
                "\",\"payload\":{\"value\":{\"kind\":\"value\",\"value\":null}}}");
            var nullOutcome = await nullCall;
            Assert.False(nullOutcome.IsError, nullOutcome.Message);
            Assert.Equal(JsonValueKind.Null, nullOutcome.Value?.GetProperty("value").ValueKind);
            var voidCall = harness.Manager.InvokeActorAsync(
                grant.Token, pluginId, "@maieutics/probe/main", "math", "double", args, deadline.Token);
            var voidSent = await harness.Host.ReadSentAsync(deadline.Token);
            var voidEnvelope = JsonSerializer.Deserialize(voidSent, ReplControlJsonContext.Default.ReplEnvelope)!;
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" +
                voidEnvelope.CorrelationId + "\",\"payload\":{\"value\":{\"kind\":\"void\"}}}");
            var voidOutcome = await voidCall;
            Assert.False(voidOutcome.IsError, voidOutcome.Message);
            Assert.Equal("void", voidOutcome.Value?.GetProperty("kind").GetString());
            var malformedCall = harness.Manager.InvokeActorAsync(
                grant.Token, pluginId, "@maieutics/probe/main", "math", "double", args, deadline.Token);
            var malformedSent = await harness.Host.ReadSentAsync(deadline.Token);
            var malformedEnvelope = JsonSerializer.Deserialize(
                malformedSent, ReplControlJsonContext.Default.ReplEnvelope)!;
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"host.invokeResult\",\"correlationId\":\"" +
                malformedEnvelope.CorrelationId + "\",\"payload\":{\"value\":{\"kind\":\"unknown\"}}}");
            var malformedOutcome = await malformedCall;
            Assert.True(malformedOutcome.IsError);
            Assert.Equal("actor_result_encoding", malformedOutcome.Code);
            harness.Manager.RevokeSsrFragmentGrant(grant.Token);
            var revoked = await harness.Manager.InvokeActorAsync(
                grant.Token, pluginId, "@maieutics/probe/main", "math", "double", args, deadline.Token);
            Assert.True(revoked.IsError);
            Assert.Equal("actor_grant_invalid", revoked.Code);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, recursive: true);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task InvokeErrorResponseCompletesWithTheTypedFailure()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);

        var invoke = harness.Manager.InvokeExtensionPointAsync(
            "plugin-1",
            "./main",
            ReplExtensionPointName.ToolPreInvoke,
            request: null,
            deadline.Token);

        var envelope = EnvelopeOf(await harness.Host.ReadSentAsync(deadline.Token));
        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"host.invokeError\",\"correlationId\":\"" + envelope.CorrelationId +
            "\",\"payload\":{\"code\":\"extension_failed\",\"message\":\"boom\"}}");

        var outcome = await invoke;
        Assert.True(outcome.IsError);
        Assert.Equal("extension_failed", outcome.Code);
        Assert.Equal("boom", outcome.Message);
        Assert.Null(outcome.Value);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentSendsAreSerializedThroughTheOutboundQueue()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);
        harness.Manager.CapabilityExecutor = (_, arguments, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(
                new { status = "ok", value = arguments.GetProperty("marker").GetInt32() }));

        // 12 concurrent capability invokes: the bounded outbound queue serializes
        // the reply frames on the one WebSocket without interleaving or send faults,
        // and every correlated answer reaches the host. Parallel.For completes before
        // the harness's using scope ends.
        // ReSharper disable once AccessToDisposedClosure
        Parallel.For(0, 12, index =>
        {
            harness.Manager.HandleHostMessage(
                "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-" + index + "\"," +
                "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"tools.invoke\"," +
                "\"payload\":{\"tool\":\"probe\",\"arguments\":{\"marker\":" + index + "}}}}");
        });

        var markers = new List<int>();
        for (var index = 0; index < 12; index++)
        {
            var sent = await harness.Host.ReadSentAsync(deadline.Token);
            var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
            Assert.Equal("capability.result", envelope.Type);
            var payload = JsonSerializer.Deserialize(
                envelope.Payload!.Value.GetRawText(),
                ReplControlJsonContext.Default.CapabilityResultPayload)!;
            markers.Add(payload.Result.GetProperty("value").GetInt32());
        }

        Assert.Equivalent(Enumerable.Range(0, 12), markers);
    }

    [Fact(Timeout = 60_000)]
    public async Task CapabilityInvokeServesTheCataloguedCapability()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);
        var executed = new List<string>();
        harness.Manager.CapabilityExecutor = (tool, _, _) =>
        {
            executed.Add(tool);
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new { status = "ok", value = $"ran:{tool}" }));
        };

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-1\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"tools.invoke\"," +
            "\"payload\":{\"tool\":\"workspace_list\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.result", envelope.Type);
        Assert.Equal("cap-1", envelope.CorrelationId);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.CapabilityResultPayload)!;
        Assert.Equal("ok", payload.Result.GetProperty("status").GetString());
        Assert.Equal("ran:workspace_list", payload.Result.GetProperty("value").GetString());
        Assert.Equal("workspace_list", Assert.Single(executed));
    }

    [Fact(Timeout = 60_000)]
    public async Task CapabilityInvokeRefusesUnknownCapabilitiesBeforeAnyGrantCheck()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);
        var executorRan = false;
        harness.Manager.CapabilityExecutor = (_, _, _) =>
        {
            executorRan = true;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));
        };

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-2\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"filesystem.write\"," +
            "\"payload\":{\"tool\":\"workspace_write\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.error", envelope.Type);
        Assert.Equal("cap-2", envelope.CorrelationId);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.BusErrorPayload)!;
        Assert.Equal("capability_unknown", payload.Code);
        Assert.False(executorRan);
    }

    [Fact(Timeout = 60_000)]
    public async Task CapabilityInvokeDeniesUndeclaredCapabilities()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        // No grants recorded for plugin-1: deny-by-default.
        harness.Manager.CapabilityExecutor = (_, _, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-3\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"tools.invoke\"," +
            "\"payload\":{\"tool\":\"workspace_list\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.error", envelope.Type);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.BusErrorPayload)!;
        Assert.Equal("capability_denied", payload.Code);
    }

    [Fact(Timeout = 60_000)]
    public async Task CapabilityInvokeAnswersUnavailableWithoutABoundExecutor()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-4\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"tools.invoke\"," +
            "\"payload\":{\"tool\":\"workspace_list\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.error", envelope.Type);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.BusErrorPayload)!;
        Assert.Equal("capability_unavailable", payload.Code);
    }

    [Fact(Timeout = 60_000)]
    public async Task InvokeTimesOutWhenTheHostNeverAnswers()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var harness = await CreateHarnessAsync(deadline.Token);

        // The simulated host never answers; the caller's own 30s deadline cancels the call
        // first (the manager's ceiling for a budget-less call is InvokeTimeout, also 30s, so
        // either may win). The timeout token is linked from the caller's token, so a caller
        // cancellation cancels promptly too.
        var invoke = harness.Manager.InvokeExtensionPointAsync(
            "plugin-1",
            "./main",
            ReplExtensionPointName.ToolPreInvoke,
            request: null,
            deadline.Token);
        _ = await harness.Host.ReadSentAsync(deadline.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await invoke; });
    }

    [Fact(Timeout = 60_000)]
    public async Task InvokeCancelsPromptlyWhenTheCallerCancels()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);

        using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var invoke = harness.Manager.InvokeExtensionPointAsync(
            "plugin-1",
            "./main",
            ReplExtensionPointName.ToolPreInvoke,
            request: null,
            callCancellation.Token);
        _ = await harness.Host.ReadSentAsync(deadline.Token);

        await callCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await invoke; });
    }

    [Fact(Timeout = 60_000)]
    public async Task HostDisconnectFailsPendingInvokes()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);

        var invoke = harness.Manager.InvokeExtensionPointAsync(
            "plugin-1",
            "./main",
            ReplExtensionPointName.ToolPreInvoke,
            request: null,
            deadline.Token);
        _ = await harness.Host.ReadSentAsync(deadline.Token);

        // Closing the host connection runs the manager's receive-loop finally, which fails every
        // pending invoke with a typed host_disconnected outcome (never a hang).
        harness.Host.Dispose();

        var outcome = await invoke;
        Assert.True(outcome.IsError);
        Assert.Equal("host_disconnected", outcome.Code);
        Assert.Contains("closed", outcome.Message);
    }

    [Fact]
    public void ResponsesForUnknownCorrelationIdsAreIgnored()
    {
        var registry = new ReplControlSessionRegistry();
        var manager = new PluginHostManager(
            Path.Combine(Path.GetTempPath(), $"mc-host-invoke-{Guid.NewGuid():N}"),
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            ReplControlHost.CreateSocketPath(),
            new DenoReplOptions(),
            new PluginHostModule(),
            registry,
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            TimeProvider.System);

        // Unknown message types and stale responses must never crash the host receive loop.
        manager.HandleHostMessage(
            """{"version":1,"type":"host.invokeResult","correlationId":"unknown","payload":{"value":{}}}""");
        manager.HandleHostMessage(
            """{"version":1,"type":"host.invokeError","correlationId":"unknown","payload":{"code":"x","message":"y"}}""");
        manager.HandleHostMessage("not-json");
    }

    [Fact(Timeout = 60_000)]
    public async Task SecondAttachIsRefusedWhileOneIsLiveAndReattachWorksAfterDetach()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);

        // A second live host connection must be refused (policy-violation close), never silently
        // overwrite the first socket's outbound queue and writer.
        var second = new FakeHostWebSocket();
        await harness.Manager.AttachHostAsync(second, deadline.Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, second.CloseStatus);
        Assert.Equal(WebSocketState.Closed, second.State);

        // The first connection still owns the surface: a capability invoke is answered on it.
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);
        harness.Manager.CapabilityExecutor = (_, _, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));
        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"cap-after-refusal\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"tools.invoke\"," +
            "\"payload\":{\"tool\":\"workspace_list\",\"arguments\":{}}}}");
        var stillFirst = await harness.Host.ReadSentAsync(deadline.Token);
        Assert.Contains("cap-after-refusal", stillFirst);

        // After the live host detaches, a fresh attach is accepted again. The old detach finishes
        // asynchronously (the receive loop unwinds on its own path), so await the manager's
        // release signal — completed by the same locked transition that clears the attach slot —
        // instead of racing re-attach attempts against the unwind: until the unwind lands, a
        // refused attach completes instantly and an attempt-count retry loop spins without
        // waiting (the CI failure mode).
        var released = harness.Manager.HostConnectionReleased;
        harness.Host.Dispose();
        await released.WaitAsync(TimeSpan.FromSeconds(30), deadline.Token);

        var thirdAttached = harness.Manager.HostConnectionAttached;
        var third = new FakeHostWebSocket();
        var thirdAttach = harness.Manager.AttachHostAsync(third, deadline.Token);
        // The manager completes the attach signal only for an accepted connection: a refused
        // attach closes the socket without touching the signal, so awaiting it proves the fresh
        // attach was accepted instead of probing a bounded window for the refusal.
        await thirdAttached.WaitAsync(TimeSpan.FromSeconds(30), deadline.Token);
        Assert.Null(third.CloseStatus);
        Assert.True(harness.Manager.GetStatus().ControlConnected);
        third.Dispose();
        await thirdAttach;
    }

    private static ReplEnvelope EnvelopeOf(string json)
    {
        return JsonSerializer.Deserialize(json, ReplControlJsonContext.Default.ReplEnvelope)!;
    }

    /// <summary>Attaches a simulated host directly to the manager (the same receive loop a real
    /// control-host connection feeds). The fake socket captures the kernel's outgoing envelopes;
    /// the simulated host answers by driving <see cref="PluginHostManager.HandleHostMessage"/>
    /// directly. A fake deno executable keeps the manager's real host process from racing the
    /// simulated socket.</summary>
    internal static Task<HostHarness> CreateHarnessAsync(CancellationToken cancellationToken,
        PluginWorkspaceCapabilities? workspaceCapabilities = null, bool includeBuiltInPlugins = false)
    {
        return CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-host-invoke-{Guid.NewGuid():N}"),
            cancellationToken, workspaceCapabilities: workspaceCapabilities,
            includeBuiltInPlugins: includeBuiltInPlugins);
    }

    /// <summary>Same harness over a caller-supplied plugins root, so lifecycle tests can seed
    /// or mutate the watched plugin set (the restart seam) before and after the manager starts
    /// watching it.</summary>
    internal static async Task<HostHarness> CreateHarnessAsync(string pluginsRoot, CancellationToken cancellationToken,
        string? approvalsPath = null, TimeProvider? timeProvider = null,
        PluginWorkspaceCapabilities? workspaceCapabilities = null, bool includeBuiltInPlugins = false)
    {
        var manager = new PluginHostManager(
            pluginsRoot,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            ReplControlHost.CreateSocketPath(),
            new DenoReplOptions { Executable = FakeDenoExecutable.Path },
            new PluginHostModule(),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            timeProvider ?? TimeProvider.System,
            pluginApprovalsPath: approvalsPath,
            workspaceCapabilities: workspaceCapabilities,
            includeBuiltInPlugins: includeBuiltInPlugins);
        await manager.StartAsync(cancellationToken);

        var fakeSocket = new FakeHostWebSocket();
        var attached = manager.HostConnectionAttached;
        var attach = manager.AttachHostAsync(fakeSocket, cancellationToken);
        // The manager completes the attach signal in the same locked transition that installed
        // the socket, so the awaited task proves acceptance instead of inferring it from the
        // fake's first receive or polling GetStatus().ControlConnected.
        await attached.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        Assert.True(manager.GetStatus().ControlConnected);

        var harness = new HostHarness(fakeSocket, manager);
        // Keep the attach loop referenced so the fake socket is read until the harness disposes it.
        _ = attach;
        return harness;
    }

    internal sealed class HostHarness : IAsyncDisposable
    {
        internal HostHarness(FakeHostWebSocket host, PluginHostManager manager)
        {
            Host = host;
            Manager = manager;
        }

        internal FakeHostWebSocket Host { get; }

        internal PluginHostManager Manager { get; }

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            await Manager.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task IdeQueryCapabilityInvokesWhitelistedReadTools()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["ide.query"]);
        var executed = new List<string>();
        harness.Manager.CapabilityExecutor = (tool, _, _) =>
        {
            executed.Add(tool);
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new { status = "ok", value = $"ide:{tool}" }));
        };

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"ide-1\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"ide.query\"," +
            "\"payload\":{\"tool\":\"ide_diagnostics\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.result", envelope.Type);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.CapabilityResultPayload)!;
        Assert.Equal("ide:ide_diagnostics", payload.Result.GetProperty("value").GetString());
        Assert.Equal("ide_diagnostics", Assert.Single(executed));
    }

    [Fact(Timeout = 60_000)]
    public async Task IdeQueryCapabilityRejectsWriteToolsByWhitelist()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using var harness = await CreateHarnessAsync(deadline.Token);
        harness.Manager.SetCapabilityGrants("plugin-1", ["ide.query"]);
        var executorRan = false;
        harness.Manager.CapabilityExecutor = (_, _, _) =>
        {
            executorRan = true;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));
        };

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"ide-2\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"ide.query\"," +
            "\"payload\":{\"tool\":\"ide_apply_edit\",\"arguments\":{}}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope)!;
        Assert.Equal("capability.error", envelope.Type);
        var payload = JsonSerializer.Deserialize(
            envelope.Payload!.Value.GetRawText(),
            ReplControlJsonContext.Default.BusErrorPayload)!;
        Assert.Equal("invalid_capability_invoke", payload.Code);
        Assert.False(executorRan, "write tools are unreachable through ide.query");
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkspaceReadCapabilityRequiresTheGrantAndServesKernelResolvedPaths()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        using var workspace = TemporaryWorkspace.Create();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "AGENTS.md"), "rules\n", deadline.Token);
        var capability = new PluginWorkspaceCapabilities(Workspace.Create(workspace.Path, workspace.Path));
        await using var harness = await CreateHarnessAsync(deadline.Token, workspaceCapabilities: capability);
        harness.Manager.SetCapabilityGrants("plugin-1", [ReplCapabilityName.WorkspaceRead]);

        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"workspace-1\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"workspace.read\"," +
            "\"payload\":{\"method\":\"stat\",\"uri\":\"workspace://local/AGENTS.md\"}}}");

        var sent = await harness.Host.ReadSentAsync(deadline.Token);
        var envelope = JsonSerializer.Deserialize(sent, ReplControlJsonContext.Default.ReplEnvelope) ??
                       throw new InvalidOperationException("Missing capability result.");
        Assert.Equal("capability.result", envelope.Type);
        var envelopePayload = envelope.Payload ?? throw new InvalidOperationException("Missing capability payload.");
        var result = JsonSerializer.Deserialize(
            envelopePayload.GetRawText(),
            ReplControlJsonContext.Default.CapabilityResultPayload) ??
            throw new InvalidOperationException("Missing capability result payload.");
        Assert.True(result.Result.GetProperty("exists").GetBoolean());
        Assert.Equal("file", result.Result.GetProperty("kind").GetString());

        harness.Manager.SetCapabilityGrants("plugin-1", []);
        harness.Manager.HandleHostMessage(
            "{\"version\":1,\"type\":\"capability.invoke\",\"correlationId\":\"workspace-2\"," +
            "\"payload\":{\"pluginId\":\"plugin-1\",\"capability\":\"workspace.read\"," +
            "\"payload\":{\"method\":\"getRoots\"}}}");
        var denied = JsonSerializer.Deserialize(
            await harness.Host.ReadSentAsync(deadline.Token), ReplControlJsonContext.Default.ReplEnvelope) ??
            throw new InvalidOperationException("Missing capability error.");
        Assert.Equal("capability.error", denied.Type);
        var deniedPayload = denied.Payload ?? throw new InvalidOperationException("Missing capability error payload.");
        var error = JsonSerializer.Deserialize(
            deniedPayload.GetRawText(), ReplControlJsonContext.Default.BusErrorPayload) ??
            throw new InvalidOperationException("Missing capability error body.");
        Assert.Equal("capability_denied", error.Code);
    }
}

public sealed class IdeQueryWhitelistSyncTests
{
    /// <summary>Pins the plugin-side ide.query whitelist against the kernel's
    /// read-only IDE tool names: the two lists must stay aligned when the read
    /// group changes, and write tools must stay unreachable through the
    /// capability (ADR 0042 stage D).</summary>
    [Fact]
    public void IdeQueryWhitelistMatchesTheKernelReadGroup()
    {
        Assert.Equivalent(new[] { "ide_diagnostics", "ide_hover", "ide_navigate", "ide_document_symbols", "ide_workspace_symbols", "ide_request" }, PluginHostManager.IdeQueryToolNames);
        Assert.Empty(PluginHostManager.IdeQueryToolNames.Intersect([
            "ide_apply_edit", "ide_format_document", "ide_rename", "ide_code_actions",
        ]));
    }
}
