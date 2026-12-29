using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Processes;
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
///     simulated-host seam (<see cref="PluginHostManager.AttachHostAsync(System.Net.WebSockets.WebSocket, System.Threading.CancellationToken)"/> +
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
        string? approvalsPath = null;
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

            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await CreateHarnessAsync(
                pluginsRoot,
                deadline.Token,
                approvalsPath: approvalsPath);
            var pluginId = Path.GetFileName(pluginsRoot);
            var fragment = await harness.Manager.GetSsrFragmentAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(fragment);
            Assert.Equal("<template><p>card</p></template>", fragment.Source);
            var staleGrant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(staleGrant);
            var args = new byte[] { 1, 2, 3 };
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
            var staleCall = harness.Manager.InvokeActorAsync(
                staleGrant.Token,
                staleGrant.RenderId,
                pluginId,
                "@maieutics/probe/main",
                "math",
                "double",
                1,
                args,
                deadline.Token);
            if (staleCall.IsCompleted)
            {
                var early = await staleCall;
                Assert.Fail($"actor bridge stopped before host.invoke: {early.Code}: {early.Message}");
            }
            var (staleInvokeHeader, _) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            harness.Manager.HandleHostMessage(unrelatedRegistry);
            QueueActorResult(
                harness.Host,
                Assert.IsType<string>(staleInvokeHeader.CorrelationId),
                "value",
                [42]);
            var staleOutcome = await staleCall;
            Assert.True(staleOutcome.IsError);
            Assert.Equal("actor_grant_invalid", staleOutcome.Code);

            var grant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(grant);
            harness.Manager.HandleHostMessage(unrelatedRegistry);
            harness.Manager.RefreshPluginEnablement();
            var missingGrant = await harness.Manager.InvokeActorAsync(
                "missing-grant", "missing-render", pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            Assert.True(missingGrant.IsError);
            Assert.Equal("actor_grant_invalid", missingGrant.Code);
            var wrongRender = await harness.Manager.InvokeActorAsync(
                grant.Token, "other-render", pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            Assert.True(wrongRender.IsError);
            Assert.Equal("actor_grant_invalid", wrongRender.Code);
            var wrongTarget = await harness.Manager.InvokeActorAsync(
                grant.Token, grant.RenderId, pluginId, "@maieutics/other/main", "math", "double", 1, args, deadline.Token);
            Assert.True(wrongTarget.IsError);
            Assert.Equal("actor_forbidden", wrongTarget.Code);
            var otherGrant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(otherGrant);
            Assert.NotEqual(grant.RenderId, otherGrant.RenderId);
            var substitutedGrant = await harness.Manager.InvokeActorAsync(
                grant.Token, otherGrant.RenderId, pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            Assert.True(substitutedGrant.IsError);
            Assert.Equal("actor_grant_invalid", substitutedGrant.Code);
            var call = harness.Manager.InvokeActorAsync(
                grant.Token,
                grant.RenderId,
                pluginId,
                "@maieutics/probe/main",
                "math",
                "double",
                1,
                args,
                deadline.Token);
            if (call.IsCompleted)
            {
                var early = await call;
                Assert.Fail($"actor bridge stopped before host.invoke: {early.Code}: {early.Message}");
            }

            var (invokeHeader, invokePayload) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            Assert.Equal(pluginId, invokeHeader.PluginId);
            Assert.Equal("main", invokeHeader.ExportName);
            Assert.Equal("@maieutics/probe/main", invokeHeader.Specifier);
            Assert.Equal("math", invokeHeader.Actor);
            Assert.Equal("double", invokeHeader.Method);
            Assert.Equal(1, invokeHeader.ArgumentCount);
            Assert.Equal(args, invokePayload);
            var correlationId = Assert.IsType<string>(invokeHeader.CorrelationId);
            Assert.Equal(32, Assert.IsType<string>(invokeHeader.CallId).Length);

            QueueActorResult(harness.Host, correlationId, "value", [42]);
            var outcome = await call;
            Assert.False(outcome.IsError, outcome.Message);
            Assert.Equal("value", outcome.Kind);
            Assert.Equal(new byte[] { 42 }, outcome.ValueGraph);
            var nullCall = harness.Manager.InvokeActorAsync(
                grant.Token, grant.RenderId, pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            var (nullInvokeHeader, _) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            QueueActorResult(
                harness.Host,
                Assert.IsType<string>(nullInvokeHeader.CorrelationId),
                "value",
                [0]);
            var nullOutcome = await nullCall;
            Assert.False(nullOutcome.IsError, nullOutcome.Message);
            Assert.Equal("value", nullOutcome.Kind);
            Assert.Equal(new byte[] { 0 }, nullOutcome.ValueGraph);
            var voidCall = harness.Manager.InvokeActorAsync(
                grant.Token, grant.RenderId, pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            var (voidInvokeHeader, _) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            QueueActorResult(
                harness.Host,
                Assert.IsType<string>(voidInvokeHeader.CorrelationId),
                "void");
            var voidOutcome = await voidCall;
            Assert.False(voidOutcome.IsError, voidOutcome.Message);
            Assert.Equal("void", voidOutcome.Kind);
            Assert.Null(voidOutcome.ValueGraph);
            var malformedCall = harness.Manager.InvokeActorAsync(
                grant.Token, grant.RenderId, pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            var (malformedInvokeHeader, _) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            QueueActorResult(
                harness.Host,
                Assert.IsType<string>(malformedInvokeHeader.CorrelationId),
                "unknown");
            var malformedOutcome = await malformedCall;
            Assert.True(malformedOutcome.IsError);
            Assert.Equal("actor_result_encoding", malformedOutcome.Code);
            harness.Manager.RevokeSsrFragmentGrant(grant.Token);
            var revoked = await harness.Manager.InvokeActorAsync(
                grant.Token, grant.RenderId, pluginId, "@maieutics/probe/main", "math", "double", 1, args, deadline.Token);
            Assert.True(revoked.IsError);
            Assert.Equal("actor_grant_invalid", revoked.Code);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, recursive: true);
            DeleteApprovalsFile(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task MultiWorkerActorBridgeUsesTheExplicitApprovedRequesterWorker()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var pluginsRoot = await CreateActorPluginRootAsync(
            """
            {
              "isolation": "auto",
              "entrypoints": { "worker": {
                "helper": ["./helper.ts"],
                "main": ["./mod.ts"]
              } },
              "actorRequester": "main",
              "ssrFragments": { "card": "./card.vue" }
            }
            """,
            deadline.Token);
        string? approvalsPath = null;
        try
        {
            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await CreateHarnessAsync(
                pluginsRoot,
                deadline.Token,
                approvalsPath: approvalsPath);
            var pluginId = Path.GetFileName(pluginsRoot);
            var grant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(grant);
            var call = harness.Manager.InvokeActorAsync(
                grant.Token,
                grant.RenderId,
                pluginId,
                "@maieutics/probe/main",
                "math",
                "double",
                1,
                [1, 2, 3],
                deadline.Token);
            if (call.IsCompleted)
            {
                var early = await call;
                Assert.Fail($"actor bridge stopped before host.invoke: {early.Code}: {early.Message}");
            }
            var (header, _) = await ReadActorInvokeAsync(harness.Host, deadline.Token);
            Assert.Equal("main", header.ExportName);
            QueueActorResult(harness.Host, Assert.IsType<string>(header.CorrelationId), "value", [42]);
            var outcome = await call;
            Assert.False(outcome.IsError, outcome.Message);
            Assert.Equal("value", outcome.Kind);
            Assert.Equal(new byte[] { 42 }, outcome.ValueGraph);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, recursive: true);
            DeleteApprovalsFile(approvalsPath);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task MultiWorkerActorBridgeWithoutARequesterFailsClosedWhileTheFragmentRemainsReadable()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The simulated host attaches over a Unix-socket Kestrel harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var pluginsRoot = await CreateActorPluginRootAsync(
            """
            {
              "isolation": "auto",
              "entrypoints": { "worker": {
                "main": ["./mod.ts"],
                "helper": ["./helper.ts"]
              } },
              "ssrFragments": { "card": "./card.vue" }
            }
            """,
            deadline.Token);
        string? approvalsPath = null;
        try
        {
            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            await using var harness = await CreateHarnessAsync(
                pluginsRoot,
                deadline.Token,
                approvalsPath: approvalsPath);
            var pluginId = Path.GetFileName(pluginsRoot);
            var fragment = await harness.Manager.GetSsrFragmentAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(fragment);
            Assert.Equal("<template><p>card</p></template>", fragment.Source);
            var grant = await harness.Manager.AcquireSsrFragmentGrantAsync(pluginId, "card", deadline.Token);
            Assert.NotNull(grant);
            var outcome = await harness.Manager.InvokeActorAsync(
                grant.Token,
                grant.RenderId,
                pluginId,
                "@maieutics/probe/main",
                "math",
                "double",
                1,
                [1, 2, 3],
                deadline.Token);
            Assert.True(outcome.IsError);
            Assert.Equal("actor_unavailable", outcome.Code);
        }
        finally
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, recursive: true);
            DeleteApprovalsFile(approvalsPath);
        }
    }

    private static void DeleteApprovalsFile(string? approvalsPath)
    {
        if (!string.IsNullOrWhiteSpace(approvalsPath) && File.Exists(approvalsPath))
            File.Delete(approvalsPath);
    }

    private static async Task<string> CreateActorPluginRootAsync(
        string maieuticsJson,
        CancellationToken cancellationToken)
    {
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
                cancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "maieutics.json"), maieuticsJson, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "mod.ts"), "export {};", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "helper.ts"), "export {};", cancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "card.vue"),
                "<template><p>card</p></template>",
                cancellationToken);
            return pluginsRoot;
        }
        catch
        {
            if (Directory.Exists(pluginsRoot)) Directory.Delete(pluginsRoot, recursive: true);
            throw;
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
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (_, arguments, _) =>
                Task.FromResult(JsonSerializer.SerializeToElement(
                    new { status = "ok", value = arguments.GetProperty("marker").GetInt32() })));
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);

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
        var executed = new List<string>();
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (tool, _, _) =>
            {
                executed.Add(tool);
                return Task.FromResult(JsonSerializer.SerializeToElement(
                    new { status = "ok", value = $"ran:{tool}" }));
            });
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);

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
        var executorRan = false;
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (_, _, _) =>
            {
                executorRan = true;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));
            });
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);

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
        // No grants recorded for plugin-1: deny-by-default.
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (_, _, _) =>
                Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" })));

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
            ReplControlHost.CreateSocketPath(TestApplicationPaths.Default),
            new DenoReplOptions(),
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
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
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (_, _, _) =>
                Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" })));

        // A second live host connection must be refused (policy-violation close), never silently
        // overwrite the first socket's outbound queue and writer.
        var second = new FakeHostWebSocket();
        await harness.Manager.AttachHostAsync(second, deadline.Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, second.CloseStatus);
        Assert.Equal(WebSocketState.Closed, second.State);

        // The first connection still owns the surface: a capability invoke is answered on it.
        harness.Manager.SetCapabilityGrants("plugin-1", ["tools.invoke"]);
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

    private static async Task<(ActorWireHeader Header, byte[] Payload)> ReadActorInvokeAsync(
        FakeHostWebSocket host,
        CancellationToken cancellationToken)
    {
        var frame = await host.ReadSentFrameAsync(cancellationToken);
        Assert.Equal(WebSocketMessageType.Binary, frame.Type);
        Assert.True(ActorWireProtocol.TryDecode(frame.Bytes, out var decoded, out var payload));
        var header = Assert.IsType<ActorWireHeader>(decoded);
        Assert.Equal(ActorWireProtocol.Version, header.Version);
        Assert.Equal(ActorWireProtocol.InvokeType, header.Type);
        return (header, payload);
    }

    private static void QueueActorResult(
        FakeHostWebSocket host,
        string correlationId,
        string kind,
        byte[]? payload = null)
    {
        host.QueueBinary(ActorWireProtocol.Encode(
            new ActorWireHeader(
                ActorWireProtocol.Version,
                Type: ActorWireProtocol.InvokeResultType,
                CorrelationId: correlationId,
                Kind: kind),
            payload ?? Array.Empty<byte>()));
    }

    /// <summary>Attaches a simulated host directly to the manager (the same receive loop a real
    /// control-host connection feeds). The fake socket captures the kernel's outgoing envelopes;
    /// the simulated host answers by driving <see cref="PluginHostManager.HandleHostMessage"/>
    /// directly. A fake deno executable keeps the manager's real host process from racing the
    /// simulated socket.</summary>
    internal static Task<HostHarness> CreateHarnessAsync(CancellationToken cancellationToken,
        PluginWorkspaceCapabilities? workspaceCapabilities = null, bool includeBuiltInPlugins = false,
        PluginCapabilityExecutor? capabilityExecutor = null, PluginUiFrameSink? uiFrameSink = null,
        Func<string, JsonElement?>? settingsResolver = null, Func<string, bool>? pluginEnabledResolver = null)
    {
        return CreateHarnessAsync(
            Path.Combine(Path.GetTempPath(), $"mc-host-invoke-{Guid.NewGuid():N}"),
            cancellationToken, workspaceCapabilities: workspaceCapabilities,
            includeBuiltInPlugins: includeBuiltInPlugins,
            capabilityExecutor: capabilityExecutor, uiFrameSink: uiFrameSink,
            settingsResolver: settingsResolver, pluginEnabledResolver: pluginEnabledResolver);
    }

    /// <summary>Same harness over a caller-supplied plugins root, so lifecycle tests can seed
    /// or mutate the watched plugin set (the restart seam) before and after the manager starts
    /// watching it.</summary>
    internal static async Task<HostHarness> CreateHarnessAsync(string pluginsRoot, CancellationToken cancellationToken,
        string? approvalsPath = null, TimeProvider? timeProvider = null,
        PluginWorkspaceCapabilities? workspaceCapabilities = null, bool includeBuiltInPlugins = false,
        PluginCapabilityExecutor? capabilityExecutor = null, PluginUiFrameSink? uiFrameSink = null,
        Func<string, JsonElement?>? settingsResolver = null, Func<string, bool>? pluginEnabledResolver = null,
        IProcessSandboxPolicy? processSandboxPolicy = null,
        Func<AgentSessionId, string?>? sessionWorkspaceRootResolver = null,
        PluginModelCapabilities? modelCapabilities = null,
        PermissionPolicyAcquirer? permissionAcquirer = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var manager = new PluginHostManager(
            pluginsRoot,
            Path.Combine(Path.GetTempPath(), $"mc-plugin-data-{Guid.NewGuid():N}"),
            ReplControlHost.CreateSocketPath(TestApplicationPaths.Default),
            new DenoReplOptions { Executable = FakeDenoExecutable.Path },
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            new ReplControlSessionRegistry(),
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            clock,
            pluginApprovalsPath: approvalsPath,
            includeBuiltInPlugins: includeBuiltInPlugins,
            settingsResolver: settingsResolver,
            pluginEnabledResolver: pluginEnabledResolver,
            sessionWorkspaceRootResolver: sessionWorkspaceRootResolver,
            processSandboxPolicy: processSandboxPolicy,
            modelCapabilities: modelCapabilities,
            permissionAcquirer: permissionAcquirer);
        var capabilities = new PluginCapabilityService(
            manager,
            new PluginCapabilityDispatcher(
                NullLogger<PluginCapabilityService>.Instance,
                workspace: workspaceCapabilities,
                capabilityExecutor: capabilityExecutor,
                uiFrameSink: uiFrameSink),
            clock);
        await manager.StartAsync(cancellationToken);
        await capabilities.StartAsync(cancellationToken);

        var fakeSocket = new FakeHostWebSocket();
        var attached = manager.HostConnectionAttached;
        var attach = manager.AttachHostAsync(fakeSocket, cancellationToken);
        // The manager completes the attach signal in the same locked transition that installed
        // the socket, so the awaited task proves acceptance instead of inferring it from the
        // fake's first receive or polling GetStatus().ControlConnected.
        await attached.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        Assert.True(manager.GetStatus().ControlConnected);

        var harness = new HostHarness(fakeSocket, manager, capabilities);
        // Keep the attach loop referenced so the fake socket is read until the harness disposes it.
        _ = attach;
        return harness;
    }

    internal sealed class HostHarness : IAsyncDisposable
    {
        private readonly PluginCapabilityService _capabilities;

        internal HostHarness(
            FakeHostWebSocket host,
            PluginHostManager manager,
            PluginCapabilityService capabilities)
        {
            Host = host;
            Manager = manager;
            _capabilities = capabilities;
        }

        internal FakeHostWebSocket Host { get; }

        internal PluginHostManager Manager { get; }

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            await _capabilities.DisposeAsync().ConfigureAwait(false);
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
        var executed = new List<string>();
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (tool, _, _) =>
            {
                executed.Add(tool);
                return Task.FromResult(JsonSerializer.SerializeToElement(
                    new { status = "ok", value = $"ide:{tool}" }));
            });
        harness.Manager.SetCapabilityGrants("plugin-1", ["ide.query"]);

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
        var executorRan = false;
        await using var harness = await CreateHarnessAsync(
            deadline.Token,
            capabilityExecutor: (_, _, _) =>
            {
                executorRan = true;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { status = "ok" }));
            });
        harness.Manager.SetCapabilityGrants("plugin-1", ["ide.query"]);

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
        var capability = new PluginWorkspaceCapabilities(
            SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
            acquirer: null);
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
